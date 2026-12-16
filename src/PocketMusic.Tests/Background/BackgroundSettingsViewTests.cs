using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Background;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Settings;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;
using static PocketMusic.Tests.Settings.SettingsViewTests;

namespace PocketMusic.Tests.Background;

/// <summary>
/// «Фоновые процессы»: a press switches, a finger that rests starts the process.
/// </summary>
public sealed class BackgroundSettingsViewTests
{
    [AvaloniaTest]
    public void APressSwitchesAndFollowsTheOtherPages()
    {
        using var scene = new Scene();
        var mixes = Row(scene.Page, BackgroundTexts.Editions);
        var music = Row(scene.Page, BackgroundTexts.NewMusic);
        Assert.That((mixes.IsOn, music.IsOn), Is.EqualTo((true, true)));

        Press(scene, mixes);
        Assert.That((mixes.IsOn, scene.Switches.Editions, scene.Switches.Analysis), Is.EqualTo((false, false, true)));
        Press(scene, music);
        Assert.That((music.IsOn, scene.Services.IsOperationEnabled(OutboundOperation.DiscoveryCandidates)), Is.EqualTo((false, false)));

        // The same switch in «Внешние сервисы».
        scene.Services.SetDiscoveryCandidatesEnabled(true);
        scene.Settle();
        Assert.That(music.IsOn, Is.True);
        Assert.That(scene.Runner.Started, Is.Empty);
    }

    [AvaloniaTest]
    public void WorkOnBatteryIsOneSwitchForAllProcesses()
    {
        using var scene = new Scene();
        var battery = Row(scene.Page, BackgroundTexts.Battery);
        Assert.That((battery.IsOn, battery.Description), Is.EqualTo((true, BackgroundTexts.BatteryHint)));

        Press(scene, battery);
        Assert.That((battery.IsOn, scene.Switches.OnBattery, scene.Switches.Editions, scene.Switches.Analysis), Is.EqualTo((false, false, true, true)));

        scene.Switches.OnBattery = true;
        scene.Settle();
        Assert.That(battery.IsOn, Is.True);
        Assert.That(scene.Runner.Started, Is.Empty);
    }

    [AvaloniaTest]
    public void AFingerThatRestsForFiveSecondsStartsTheProcess()
    {
        using var scene = new Scene();
        var row = Row(scene.Page, BackgroundTexts.Editions);
        var surface = (ItemSurface)row.FocusTarget;
        Assert.That(surface.HoldAfter, Is.EqualTo(TimeSpan.FromSeconds(5)));
        surface.HoldAfter = TimeSpan.FromMilliseconds(40);

        Hold(scene, row, () => scene.Runner.Started.Count > 0);

        Assert.That(scene.Runner.Started, Is.EqualTo(new[] { BackgroundProcess.Editions }));
        Assert.That(row.IsOn, Is.True, "the same finger does not switch it off");
        Assert.That(scene.Messages.Current!.Text, Is.EqualTo(BackgroundTexts.Start(BackgroundTexts.Editions, BackgroundStart.Started)));

        scene.Messages.Dismiss(scene.Messages.Current!);
        scene.Processes.End(BackgroundProcess.Editions, BackgroundResult.Done);
        Assert.That(scene.Messages.Current!.Text, Is.EqualTo(BackgroundTexts.Result(BackgroundTexts.Editions, BackgroundResult.Done)));
    }

    [AvaloniaTest]
    public void AProcessThatIsOffSaysSo()
    {
        using var scene = new Scene();
        scene.Switches.Editions = false;
        scene.Settle();
        var row = Row(scene.Page, BackgroundTexts.Editions);
        ((ItemSurface)row.FocusTarget).HoldAfter = TimeSpan.FromMilliseconds(40);

        Hold(scene, row, () => scene.Messages.Current is not null);

        Assert.That(scene.Messages.Current!.Text, Is.EqualTo(BackgroundTexts.Off(BackgroundTexts.Editions)));
        Assert.That((scene.Runner.Started.Count, row.IsOn), Is.EqualTo((0, false)));
    }

    [AvaloniaTest]
    [TestCase("ru", 1)]
    [TestCase("ru", 2)]
    [TestCase("en", 2)]
    public void EveryTextFits(string language, double scale)
    {
        using var locale = TestLanguage.Use(language);
        using var scene = new Scene(scale);
        var rows = scene.Page.GetVisualDescendants().OfType<SettingsRow>().ToArray();
        Assert.That(rows, Has.Length.GreaterThanOrEqualTo(4));
        foreach (var text in scene.Page.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)))
        {
            Assert.That(text.TextLayout.TextLines.Any(line => line.HasCollapsed), Is.False, text.Text);
            var left = text.TranslatePoint(default, scene.Window)!.Value.X;
            Assert.That((left >= 0, left + text.TextLayout.Width <= 360.5), Is.EqualTo((true, true)), text.Text);
        }
    }

    private static Point Middle(Scene scene, SettingsRow row)
    {
        row.BringIntoView();
        scene.Settle();
        return row.TranslatePoint(new Point(60, row.Bounds.Height / 2), scene.Window)!.Value;
    }

    private static void Press(Scene scene, SettingsRow row)
    {
        var at = Middle(scene, row);
        scene.Window.MouseDown(at, MouseButton.Left);
        scene.Window.MouseUp(at, MouseButton.Left);
        scene.Settle();
    }

    private static void Hold(Scene scene, SettingsRow row, Func<bool> until)
    {
        var at = Middle(scene, row);
        scene.Window.MouseDown(at, MouseButton.Left);
        ShellHarness.PumpUntil(until);
        scene.Window.MouseUp(at, MouseButton.Left);
        scene.Settle();
    }

    private sealed class Scene : IDisposable
    {
        internal Scene(double scale = 1)
        {
            Services = new ExternalServices(new MemorySettings());
            Processes = new BackgroundProcesses(Runner, new FakeNetwork(), new FakePlaying());
            Page = new BackgroundSettingsView(new BackgroundSettingsViewModel(Switches, Processes, Messages, Services));
            Window = DesignTestApp.Show(Page, width: 360, font: new DesignControlTests.Font(scale));
            Settle();
        }

        internal BackgroundProcessesTests.Runner Runner { get; } = new();

        internal BackgroundSwitches Switches { get; } = new(new MemorySettings());

        internal SnackbarQueue Messages { get; } = new(TimeProvider.System, new DesignBehaviorTests.Timeout(60));

        internal ExternalServices Services { get; }

        internal BackgroundProcesses Processes { get; }

        internal BackgroundSettingsView Page { get; }

        internal Window Window { get; }

        internal void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public void Dispose()
        {
            Window.Close();
            Messages.Dispose();
        }
    }
}
