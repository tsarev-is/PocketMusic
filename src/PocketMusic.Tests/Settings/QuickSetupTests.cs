using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Background;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Shell;
using PocketMusic.Tests.Sources.Soulseek;

namespace PocketMusic.Tests.Settings;

/// <summary>
/// «Быстрая настройка»: it comes by itself once after the first run, and as a card on «Главная» for who had the app before.
/// </summary>
public sealed class QuickSetupTests
{
    [AvaloniaTest]
    public async Task ItOpensOnceAfterTheFirstRun_AndSkippingLeadsToTheLibrary()
    {
        await using var scene = await Scene.CreateAsync(firstRunDone: false);
        var shell = scene.Shell;
        var page = shell.Get<Control>("QuickSetup");
        Assert.That(page.IsEffectivelyVisible, Is.True);

        Click(shell, "QuickSetupSkip");
        Assert.That(shell.View.GetVisualDescendants().OfType<QuickSetupView>().Any(view => view.IsEffectivelyVisible), Is.False);
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library));
        Assert.That(new QuickSetupViewModel(shell.Settings, shell.Navigator).IsOffered, Is.False, "it does not come again");
    }

    [AvaloniaTest]
    public async Task WhoHadTheAppBeforeGetsACard_WhichGoesAwayWithItsAnswer()
    {
        await using var scene = await Scene.CreateAsync(firstRunDone: true);
        var shell = scene.Shell;
        Assert.That(shell.View.GetVisualDescendants().OfType<QuickSetupView>(), Is.Empty, "it does not open over the app by itself");
        shell.Shell.SelectTab(TabId.Home);
        shell.Pump();
        var card = shell.Get<Control>("QuickSetupCard");
        Assert.That(card.IsEffectivelyVisible, Is.True);

        Click(shell, "QuickSetupNotNow");
        Assert.That(card.IsVisible, Is.False);
    }

    [AvaloniaTest]
    public async Task TheCardOpensThePage_WhereEachChoiceWorksAtOnce()
    {
        await using var scene = await Scene.CreateAsync(firstRunDone: true);
        var shell = scene.Shell;
        shell.Shell.SelectTab(TabId.Home);
        shell.Pump();
        Click(shell, "QuickSetupOpen");
        shell.View.FinishTransitions();
        shell.Pump();

        Assert.That(shell.Get<Control>("SoulseekName").IsEffectivelyVisible, Is.True);
        Assert.That(shell.Get<Control>("QuickSetupConnected").IsEffectivelyVisible, Is.False);
        Press(shell, "QuickSetupBattery");
        Assert.That(scene.Switches.OnBattery, Is.False);
        Assert.That(shell.Get<SettingsRow>("QuickSetupBattery").IsOn, Is.False);

        await scene.Soulseek.SignInAsync();
        ShellHarness.PumpUntil(() => shell.Get<Control>("QuickSetupConnected").IsEffectivelyVisible);
        Assert.That(shell.Get<TextBlock>("QuickSetupConnected").Text, Does.Contain("fake-owner"));
        Assert.That(shell.Get<Control>("SoulseekName").IsEffectivelyVisible, Is.False, "nobody is asked to sign in twice");

        Click(shell, "QuickSetupDone");
        shell.View.FinishTransitions();
        shell.Pump();
        Assert.That(shell.Get<Control>("QuickSetupCard").IsVisible, Is.False);
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
    }

    private static void Click(ShellHarness shell, string name)
    {
        shell.Get<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        shell.View.FinishTransitions();
        shell.Pump();
    }

    private static void Press(ShellHarness shell, string name)
    {
        ((Button)shell.Get<SettingsRow>(name).FocusTarget).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        shell.Pump();
    }

    private sealed class Scene : IAsyncDisposable
    {
        private readonly SnackbarQueue _messages = new(TimeProvider.System, new DesignBehaviorTests.Timeout(60));

        internal ShellHarness Shell { get; private set; } = null!;

        internal SoulseekFixture Soulseek { get; private init; } = null!;

        internal SettingsViewFixture Settings { get; } = new();

        internal BackgroundSwitches Switches { get; } = new(new MemorySettings());

        internal static async Task<Scene> CreateAsync(bool firstRunDone)
        {
            var scene = new Scene { Soulseek = await SoulseekFixture.CreateAsync() };
            await scene.Soulseek.Session.Ready;
            scene.Soulseek.BuildRunner();
            var background = new BackgroundSettingsViewModel(scene.Switches, new BackgroundProcesses(new BackgroundProcessesTests.Runner(), new FakeNetwork(), new FakePlaying()),
                scene._messages, new ExternalServices(new MemorySettings()));
            scene.Shell = ShellHarness.Create(firstRunDone: firstRunDone, quickSetup: true, configureRoots: (shell, _) => shell.Navigator.Pages.Register<QuickSetupRef>(
                _ => new QuickSetupPage(shell.QuickSetup!, new SoulseekSettingsViewModel(scene.Soulseek.Session, scene.Soulseek.Coordinator),
                    scene.Settings.Model, background),
                model => new QuickSetupView((QuickSetupPage)model), availableWithoutCollection: true));
            scene.Shell.Pump();
            return scene;
        }

        public async ValueTask DisposeAsync()
        {
            await Shell.DisposeAsync();
            await Soulseek.DisposeAsync();
            Settings.Dispose();
            _messages.Dispose();
        }
    }
}
