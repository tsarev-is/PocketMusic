using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.Core.Recommendations.Endless;
using PocketMusic.Core.Recommendations.Facets;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Editions;
using PocketMusic.Home;
using PocketMusic.Recommendations;
using PocketMusic.Shell;
using PocketMusic.Tests.Analysis.Sound;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Recommendations;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// The chips of the moods on «Главная» and on the page «Моё радио».
/// </summary>
public sealed class MoodChipsTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        private readonly List<Window> _windows = [];

        private Fixture(EndlessQueueTests.Rig radio, ModelServer server)
        {
            (Radio, Server, Installer) = (radio, server, server.Installer());
            Messages = new SnackbarQueue(radio.Playback.Clock, new DesignBehaviorTests.Timeout());
            Actions = new RadioActions(radio.Endless, Messages, NullLogger<RadioActions>.Instance);
            Catalog = new MoodCatalog(radio.Taste.Library.Writer, Installer, radio.Taste.Library.Events);
        }

        internal EndlessQueueTests.Rig Radio { get; }
        internal ModelServer Server { get; }
        internal Core.Analysis.Sound.SoundModelInstaller Installer { get; }
        internal SnackbarQueue Messages { get; }
        internal RadioActions Actions { get; }
        internal MoodCatalog Catalog { get; }
        internal TempLibrary Library => Radio.Taste.Library;

        internal static async Task<Fixture> CreateAsync(bool installed = true, bool calm = true)
        {
            var radio = await EndlessQueueTests.Rig.CreateAsync();
            var fixture = new Fixture(radio, new ModelServer(radio.Taste.Library, "test"));
            if (installed) await fixture.Installer.DownloadAsync();
            if (calm)
                foreach (var track in radio.Rock.Take(10))
                    await radio.Taste.SoundAsync(track, TasteRig.Near(0, (int)track), relaxed: 0.9, arousal: 3.5);
            return fixture;
        }

        internal MoodChipsViewModel Model() => new(Catalog, Actions, Radio.Playback, Library.Time, NullLogger<MoodChipsViewModel>.Instance);

        internal T Show<T>(T view) where T : Control
        {
            _windows.Add(DesignTestApp.Show(view));
            return view;
        }

        internal HomeView Home(FakeHomeSource? source = null) => Show(new HomeView(new HomeViewModel(source ?? new FakeHomeSource(), new ShellNavigator(new PageRegistry()),
            editions: new EditionStore(Library.Writer, Library.Time), affinities: new AffinityStore(Library.Writer, Library.Time, NullLogger<AffinityStore>.Instance), clock: Library.Time,
            moods: Model())));

        internal MyRadioView Page()
        {
            var recommendations = new RecommendationActions(Radio.Taste.Reactions, Radio.Taste.Exposures, Radio.Taste.Session, Radio.Taste.Settings, Radio.Playback, Messages,
                NullLogger<RecommendationActions>.Instance);
            return Show(new MyRadioView(new MyRadioRef("На основе вашей коллекции"), Actions, recommendations, Model()));
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var window in _windows) window.Close();
            Actions.Dispose();
            Catalog.Dispose();
            Messages.Dispose();
            Installer.Dispose();
            Server.Dispose();
            await Radio.DisposeAsync();
        }
    }

    private static Chip[] Chips(Control root) => root.GetVisualDescendants().OfType<Chip>().Where(c => c.IsEffectivelyVisible).ToArray();

    private static Control Row(Control root) => root.GetVisualDescendants().OfType<Control>().Single(c => c.Name == "MoodChips");

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaTest]
    public async Task ATouchOnHomeStartsTheRadioOfTheMood()
    {
        await using var fixture = await Fixture.CreateAsync();
        var home = fixture.Home();
        ShellHarness.PumpUntil(() => Chips(home).Length > 0);

        var chip = Chips(home).Single();
        Assert.That(AutomationProperties.GetName(chip), Is.EqualTo("Спокойное, настроение радио, не выбрано"), "no track fits another mood");
        Click(chip);
        ShellHarness.PumpUntil(() => fixture.Radio.Queue.Current is not null);
        await fixture.Radio.SettleAsync();
        Dispatcher.UIThread.RunJobs();

        Assert.That(fixture.Radio.Queue.Entries.Select(e => e.TrackId), Is.SubsetOf(fixture.Radio.Rock.Take(10)));
        Assert.That(chip.Selected, Is.True);
        Assert.That(AutomationProperties.GetName(chip), Is.EqualTo("Спокойное, настроение радио, выбрано"));
        Assert.That(ShellTexts.PlayingFrom(fixture.Radio.Queue.Source), Is.EqualTo("Играет из: Моё радио · Спокойное"));

        // Another source takes the mark away.
        fixture.Radio.Playback.StartAlbum();
        ShellHarness.PumpUntil(() => !chip.Selected);
    }

    [AvaloniaTest]
    public async Task TheSecondTouchOnThePageOfTheRadioTakesTheMoodOff()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Page();
        ShellHarness.PumpUntil(() => Chips(page).Length > 0);
        var chip = Chips(page).Single();
        Click(chip);
        ShellHarness.PumpUntil(() => fixture.Radio.Queue.Current is not null);
        await fixture.Radio.SettleAsync();
        var current = fixture.Radio.Queue.Current;

        Click(chip);
        ShellHarness.PumpUntil(() => RadioSeed.Of(fixture.Radio.Queue.Source) == RadioSeed.MyRadio);
        await fixture.Radio.SettleAsync();
        Dispatcher.UIThread.RunJobs();

        Assert.That(chip.Selected, Is.False);
        Assert.That(fixture.Radio.Queue.Current, Is.EqualTo(current), "the music does not stop");
        Assert.That(fixture.Radio.Queue.Upcoming, Has.Exactly(3).Items);
        Assert.That(fixture.Messages.Current, Is.Null);
    }

    [AvaloniaTest]
    public async Task AMoodThatCannotStartGivesTheMarkBackAndSaysWhy()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Page();
        ShellHarness.PumpUntil(() => Chips(page).Length > 0);
        foreach (var track in fixture.Radio.Rock.Take(10))
            await fixture.Radio.Taste.ListenAsync(track, ago: TimeSpan.FromHours(1));

        var chip = Chips(page).Single();
        Click(chip);
        ShellHarness.PumpUntil(() => fixture.Messages.Current is not null);
        Dispatcher.UIThread.RunJobs();

        Assert.That(fixture.Messages.Current!.Text, Is.EqualTo("Всё подходящее звучало в последние часы"));
        Assert.That(chip.Selected, Is.False);
        Assert.That(EditionTexts.NoRadio(Core.Recommendations.RecommendationOutcome.NoCandidates, RadioSeed.Of(RadioMood.Run)), Is.EqualTo("Подходящих треков сейчас нет"));
    }

    [AvaloniaTest]
    public async Task WithoutAModelTheRowTakesNoPlace()
    {
        await using var fixture = await Fixture.CreateAsync(installed: false);
        var home = fixture.Home();
        Assert.That(Row(home).IsVisible, Is.False, "not for a moment");
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();
        Assert.That(Row(home).IsVisible, Is.False);
        Assert.That(Row(home).Bounds.Height, Is.Zero);

        // The moods appear with the model, without a restart.
        await fixture.Installer.DownloadAsync();
        ShellHarness.PumpUntil(() =>
        {
            fixture.Library.Time.Advance(TimeSpan.FromSeconds(1));
            return Chips(home).Length > 0;
        });
        Assert.That(Row(home).IsVisible, Is.True);
        await fixture.Installer.DeleteAsync();
        ShellHarness.PumpUntil(() =>
        {
            fixture.Library.Time.Advance(TimeSpan.FromSeconds(1));
            return !Row(home).IsVisible;
        });
    }

    [AvaloniaTest]
    public async Task WithAModelAndNoFittingTrackThereIsNoRowEither()
    {
        await using var fixture = await Fixture.CreateAsync(calm: false);
        await fixture.Radio.Taste.SoundAsync(fixture.Radio.Opera[0], TasteRig.Near(0, 1));
        var home = fixture.Home();
        ShellHarness.PumpUntil(() => !Row(home).IsVisible);

        // The analysis of the night finds one that runs, at the half tempo.
        await fixture.Radio.Taste.SoundAsync(fixture.Radio.Opera[1], TasteRig.Near(0, 2), bpm: 85);
        fixture.Library.Events.RaiseSound([fixture.Radio.Opera[1]]);
        ShellHarness.PumpUntil(() =>
        {
            fixture.Library.Time.Advance(TimeSpan.FromSeconds(1));
            return Chips(home).Length > 0;
        });

        Assert.That(Chips(home).Select(c => c.Name), Is.EqualTo(new[] { "MoodRun" }));
    }

    [AvaloniaTest]
    public async Task TheRowStandsBetweenTheRadioAndTheShelvesAndScrollsSideways()
    {
        await using var fixture = await Fixture.CreateAsync();
        var taste = fixture.Radio.Taste;
        await taste.SoundAsync(fixture.Radio.Opera[0], TasteRig.Near(0, 1), arousal: 7, dance: 0.9, sad: 0.8, bpm: 170);
        await taste.SoundAsync(fixture.Radio.Opera[1], TasteRig.Near(0, 1), voice: 0.1, arousal: 4.5);
        var home = fixture.Home();
        ShellHarness.PumpUntil(() => Chips(home).Length == 6);
        home.UpdateLayout();

        Assert.That(Chips(home).Select(c => AutomationProperties.GetName(c)!.Split(',')[0]),
            Is.EqualTo(new[] { "Спокойное", "Энергичное", "Грустное", "Танцевальное", "Для работы", "Бег" }));
        var sections = (Panel)Row(home).Parent!;
        Assert.That(sections.Children.IndexOf(Row(home)), Is.EqualTo(sections.Children.IndexOf(ShellHarness.Find<Control>(home, "HomeRadio")!) + 1));
        var strip = home.GetVisualDescendants().OfType<ChipStrip>().Single();
        Assert.That(strip.Extent.Width, Is.GreaterThan(strip.Viewport.Width));
        Assert.That(Row(home).Bounds.Width, Is.LessThanOrEqualTo(home.Bounds.Width));
        Assert.That(Chips(home).Select(c => c.Bounds.Height), Is.All.GreaterThanOrEqualTo(48), "a finger finds it");
    }

    [AvaloniaTest]
    public async Task AMoodGoesWhenItsLastTrackIsHeardAgainAndDoesNotFit()
    {
        await using var fixture = await Fixture.CreateAsync();
        var taste = fixture.Radio.Taste;
        var runner = fixture.Radio.Opera[0];
        await taste.SoundAsync(runner, TasteRig.Near(0, 1), bpm: 170);
        await taste.SoundAsync(fixture.Radio.Opera[1], TasteRig.Near(0, 1), arousal: 7, dance: 0.9, sad: 0.8);
        await taste.SoundAsync(fixture.Radio.Opera[2], TasteRig.Near(0, 1), voice: 0.1, arousal: 4.5);
        var home = fixture.Home();
        ShellHarness.PumpUntil(() => Chips(home).Length == 6);

        await taste.SoundAsync(runner, TasteRig.Near(0, 1), bpm: 120);
        fixture.Library.Events.RaiseSound([runner]);
        ShellHarness.PumpUntil(() =>
        {
            fixture.Library.Time.Advance(TimeSpan.FromSeconds(1));
            return Chips(home).Length == 5;
        });

        Assert.That(Chips(home).Select(c => c.Name), Has.None.EqualTo("MoodRun"));
    }

    [AvaloniaTest]
    public async Task AMoodThatCannotBeTakenOffKeepsItsMark()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Page();
        ShellHarness.PumpUntil(() => Chips(page).Length > 0);
        var chip = Chips(page).Single();
        Click(chip);
        ShellHarness.PumpUntil(() => fixture.Radio.Queue.Current is not null);
        await fixture.Radio.SettleAsync();

        // The queue waits under the preview and takes no changes.
        await fixture.Radio.Playback.StartPreview(new PreviewItem("YouTubeMusic:vid00000001", "https://stream.example/a", new Dictionary<string, string>(), "Песня", "Исполнитель", 200_000));
        Click(chip);
        ShellHarness.PumpUntil(() => fixture.Messages.Current is not null);
        Dispatcher.UIThread.RunJobs();

        Assert.That(fixture.Messages.Current!.Text, Is.EqualTo("Не удалось. Попробуйте ещё раз"));
        Assert.That(RadioSeed.Of(fixture.Radio.Queue.Source)?.Mood, Is.EqualTo(RadioMood.Calm));
        ShellHarness.PumpUntil(() => chip.Selected);

        await fixture.Radio.Playback.EndPreview();
        Click(chip);
        ShellHarness.PumpUntil(() => RadioSeed.Of(fixture.Radio.Queue.Source) == RadioSeed.MyRadio && !chip.Selected);
    }

    [AvaloniaTest]
    public async Task TwoQuickTouchesAreAnsweredInTurn()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Page();
        ShellHarness.PumpUntil(() => Chips(page).Length > 0);
        var chip = Chips(page).Single();

        // The second touch comes before the player has said anything about the first.
        Click(chip);
        Click(chip);
        ShellHarness.PumpUntil(() => RadioSeed.Of(fixture.Radio.Queue.Source) == RadioSeed.MyRadio);
        await fixture.Radio.SettleAsync();
        Dispatcher.UIThread.RunJobs();

        Assert.That(fixture.Radio.Playback.Calls.Count(c => c.StartsWith("PlayContext", StringComparison.Ordinal)), Is.EqualTo(1), "the radio starts once");
        Assert.That(fixture.Radio.Queue.Current, Is.Not.Null);
        ShellHarness.PumpUntil(() => !chip.Selected);

        Click(chip);
        Click(chip);
        Click(chip);
        ShellHarness.PumpUntil(() => fixture.Radio.Playback.Calls.Count(c => c.StartsWith("PlayContext", StringComparison.Ordinal)) == 3 && chip.Selected);
        Assert.That(RadioSeed.Of(fixture.Radio.Queue.Source)?.Mood, Is.EqualTo(RadioMood.Calm));
    }

    [AvaloniaTest]
    public async Task UnderAStationNoMoodPlays()
    {
        await using var fixture = await Fixture.CreateAsync();
        var page = fixture.Page();
        ShellHarness.PumpUntil(() => Chips(page).Length > 0);
        var chip = Chips(page).Single();
        Click(chip);
        ShellHarness.PumpUntil(() => chip.Selected && fixture.Radio.Queue.Current is not null);
        await fixture.Radio.SettleAsync();

        await fixture.Radio.Playback.StartRadio(new Core.Radio.RadioStation(Core.Radio.RadioSource.Url, null, "Станция", "http://s.example:8000/live"));
        ShellHarness.PumpUntil(() => !chip.Selected);
        Click(chip);
        ShellHarness.PumpUntil(() => fixture.Radio.Playback.State.Radio is null && chip.Selected);
        Assert.That(RadioSeed.Of(fixture.Radio.Queue.Source)?.Mood, Is.EqualTo(RadioMood.Calm));
    }
}
