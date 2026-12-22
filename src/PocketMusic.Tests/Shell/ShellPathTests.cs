using PocketMusic.Views;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Onboarding;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.ViewModels;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// End-to-end paths through the shell: the first run, a change of configuration, the large font and the automation tree.
/// </summary>
public sealed class ShellPathTests
{
    [AvaloniaTest]
    public async Task FirstRun_WithAccessBeforehand_SkipsYourMusic()
    {
        await using var shell = ShellHarness.Create(firstRunDone: false);

        Assert.That(shell.Gate.Mode, Is.EqualTo(AccessGateMode.Hidden));
        Assert.That(shell.Shell.IsOnboardingStep, Is.False);
        Assert.That(shell.Get<Border>("TabBar").IsEffectivelyVisible, Is.True);
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library), "with nothing to ask the first run ends in «Библиотека»");
        Assert.That(shell.View.TabPanel(shell.Shell.SelectedTab).IsEffectivelyVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task FirstRun_GrantedAccess_MovesOnWithoutATouch()
    {
        await using var shell = ShellHarness.Create(firstRunDone: false, access: false);
        shell.View.Insets.Override(new Thickness(0, 24, 0, 48));
        ShellHarness.PumpUntil(() => shell.Gate.Mode == AccessGateMode.FirstRun);
        shell.Pump();

        Assert.That(shell.Shell.IsOnboardingStep, Is.True);
        Assert.That(shell.Get<Control>("AccessGate").IsEffectivelyVisible, Is.True);
        Assert.That(Grid.GetRowSpan(shell.Get<Control>("AccessGate")), Is.EqualTo(3), "the first step covers the tab bar");
        Assert.That(shell.Get<AccessGateView>("AccessGate").Padding, Is.EqualTo(new Thickness(0, 24, 0, 48)), "and keeps off the navigation bar");
        Assert.That(shell.Get<Border>("TabBar").IsVisible, Is.False);

        // The owner comes back from the system screen with the access granted.
        shell.Library.Storage.HasCollectionAccess = true;
        shell.Library.Storage.RaiseChanged();
        shell.Status.Set(Core.Library.CollectionStatus.Ready);
        ShellHarness.PumpUntil(() => shell.Gate.Mode == AccessGateMode.Hidden);
        shell.Pump();

        Assert.That(shell.Shell.IsOnboardingStep, Is.False);
        Assert.That(shell.Get<Border>("TabBar").IsVisible, Is.True);
        Assert.That(shell.Get<AccessGateView>("AccessGate").Padding.Bottom, Is.Zero, "the tab bar has the bottom inset now");
        Assert.That(shell.Library.Storage.RequestCount, Is.Zero, "no touch was needed");
        Assert.That(shell.Shell.Onboarding.IsActive, Is.False);
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library), "the first run ends in «Библиотека»");
        Assert.That(shell.Settings.Get(OnboardingCoordinator.StepKey), Is.EqualTo("Done"));
    }

    [AvaloniaTest]
    public async Task FirstRun_BackOnTheFirstStep_SendsTheAppBack_AndAFinishedRunDoesNotComeBack()
    {
        await using var shell = ShellHarness.Create(firstRunDone: false, access: false);
        ShellHarness.PumpUntil(() => shell.Gate.Mode == AccessGateMode.FirstRun);
        shell.Pump();

        Assert.That(shell.Shell.Onboarding.Current, Is.EqualTo(OnboardingStep.Access));
        Assert.That(shell.View.HandleBack(), Is.True);
        Assert.That(shell.Lifecycle.Moves, Is.EqualTo(1), "«назад» on the first step sends the app to the background");
        Assert.That(shell.Shell.IsOnboardingStep, Is.True, "the step stays");
        Assert.That(shell.Get<Control>("AccessGate").IsEffectivelyVisible, Is.True);
    }

    [AvaloniaTest]
    public async Task ChangingTheFontAndTheTheme_KeepsTheQueueSheetAndItsScroll()
    {
        await using var shell = ShellHarness.Create(tracks: 40);
        shell.StartAlbum();
        QueueSheetViewTests.OpenQueue(shell);
        var body = shell.View.Sheets.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Content is QueueSheetView);
        body.Offset = new Vector(0, 600);
        shell.Pump();

        Typography.Apply(shell.Window.Resources, new DesignControlTests.Font(1.3));
        shell.Window.RequestedThemeVariant = ThemeVariant.Dark;
        shell.Pump();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(50));

        Assert.That(shell.View.Sheets.IsOpen, Is.True);
        Assert.That(body.IsEffectivelyVisible, Is.True);
        Assert.That(body.Offset.Y, Is.EqualTo(600).Within(1));
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);
    }

    [AvaloniaTest]
    public async Task LargeFont_TheMainPathStaysInsideTheWindowAndAboveTheBottomInset()
    {
        const double bottom = 48;
        await using var shell = ShellHarness.Create(tracks: 6, fontScale: 2);
        shell.View.Insets.Override(new Thickness(0, 24, 0, bottom));
        shell.StartAlbum();

        void Press(Button button, bool tap = false)
        {
            var bounds = shell.BoundsInWindow(button);
            Assert.That(button.IsEffectivelyVisible, Is.True, button.Name);
            Assert.That(bounds.Top, Is.GreaterThanOrEqualTo(-.5), button.Name);
            Assert.That(bounds.Bottom, Is.LessThanOrEqualTo(800 - bottom + .5), $"{button.Name} at {bounds}");
            Assert.That(bounds.Left, Is.GreaterThanOrEqualTo(-.5), button.Name);
            Assert.That(bounds.Right, Is.LessThanOrEqualTo(360.5), button.Name);
            if (tap)
            {
                shell.Tap(button);
            }
            else
            {
                shell.Click(button);
            }
        }

        Press(shell.Get<Button>("TabButton.Library"));
        Press(shell.Get<MiniPlayerView>("MiniPlayer").OpenButton);
        shell.View.FinishTransitions();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(320));
        shell.Pump();
        Press(shell.Get<Button>("NowPlayingPlayPause"));
        Press(shell.Get<Button>("NextButton"));
        Press(shell.Get<Button>("QueueButton"));
        ShellHarness.Wait(TimeSpan.FromMilliseconds(320));
        shell.Pump();
        var second = shell.Queue.Rows.Where(r => r.IsUpcoming).ElementAt(1);
        Press(shell.Get<Control>("QueueRow" + second.EntryId).GetVisualDescendants().OfType<Button>().First(b => b.Name == "QueueRowMenu"));
        ShellHarness.PumpUntil(() => shell.View.LastQueueRowMenu is not null);
        Press(QueueSheetViewTests.MenuButtons(shell).Single(b => b.Name == "QueueRemove"));
        ShellHarness.PumpUntil(() => shell.Snackbars.Current?.Operation is not null);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(250));
        Assert.That(shell.Session.Queue.Entries.Select(e => e.EntryId), Does.Not.Contain(second.EntryId));

        var message = shell.Get<SnackbarHost>("Snackbars").GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Убрано из очереди");
        Assert.That(message.TextLayout.TextLines.Any(line => line.HasCollapsed), Is.False, "the message wraps, it is not cut with an ellipsis");

        // «Отменить» on the snackbar, reached by the pointer at the large font.
        var undo = shell.Get<SnackbarHost>("Snackbars").GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible);
        Press(undo, tap: true);
        ShellHarness.PumpUntil(() => shell.Session.Queue.Entries.Any(e => e.EntryId == second.EntryId));
        Assert.That(shell.Session.Queue.Upcoming.ElementAt(1).EntryId, Is.EqualTo(second.EntryId), "the track is back in its place");

        shell.View.CloseTopSheet();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(320));
        Press(shell.Get<Button>("CollapseButton"));
        shell.View.FinishTransitions();
        shell.Pump();

        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
        Assert.That(shell.Playback.Calls, Does.Contain($"Remove({second.EntryId})"));
    }

    [AvaloniaTest]
    public async Task AutomationTree_NamesTabsMiniPlayerQueueControlsAndUndo()
    {
        await using var shell = ShellHarness.Create(tracks: 4);
        shell.StartAlbum();

        var search = Peer(shell.Get<Button>("TabButton.Search"));
        Assert.That(search.GetName(), Is.EqualTo("Поиск, вкладка, 2 из 3"));
        Assert.That(search.IsKeyboardFocusable(), Is.True);
        var mini = Peer(shell.Get<MiniPlayerView>("MiniPlayer").OpenButton);
        Assert.That(mini.GetName(), Is.EqualTo("Сейчас играет: „Трек 1“, Исполнитель"));
        Assert.That(mini.IsKeyboardFocusable(), Is.True);

        QueueSheetViewTests.OpenQueue(shell);
        var second = shell.Queue.Rows.Where(r => r.IsUpcoming).ElementAt(1);
        var more = shell.Get<Control>("QueueRow" + second.EntryId).GetVisualDescendants().OfType<Button>().First(b => b.Name == "QueueRowMenu");
        Assert.That(Peer(more).GetName(), Is.EqualTo("Ещё: Трек 3"));
        Assert.That(Peer(more).IsKeyboardFocusable(), Is.True);
        Assert.That(Peer(shell.Get<Control>("QueueRow" + second.EntryId).GetVisualDescendants().OfType<Control>().First(c => c.Name == "DragHandle")).GetName(),
            Is.EqualTo("Перетащить"));

        shell.Click(more);
        ShellHarness.PumpUntil(() => shell.View.LastQueueRowMenu is not null);
        var up = QueueSheetViewTests.MenuButtons(shell).Single(b => b.Name == "QueueMoveUp");
        Assert.That(Peer(up).GetName(), Is.EqualTo("Выше"));
        Assert.That(Peer(up).IsKeyboardFocusable(), Is.True);
        var reachable = Descendants(Peer(shell.View)).Select(p => p.GetName()).ToList();

        // TalkBack focuses whatever is a control element under the finger: a text inside a button would take the focus from the
        // button, which already speaks it in its name.
        var textsInButtons = shell.View.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible)
            .SelectMany(b => b.GetVisualDescendants().OfType<TextBlock>()).Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text))
            .Where(t => Peer(t).IsControlElement()).Select(t => t.Text).ToList();
        Assert.That(textsInButtons, Is.Empty, "texts inside buttons are not separate stops for the screen reader");
        Assert.That(reachable, Does.Contain("Выше"));
        Assert.That(reachable, Does.Not.Contain("Ещё: Трек 3"), "the sheet of the queue under the row menu is out of the screen reader's reach");

        shell.Click(QueueSheetViewTests.MenuButtons(shell).Single(b => b.Name == "QueueRemove"));
        ShellHarness.PumpUntil(() => shell.Snackbars.Current?.Operation is not null);
        shell.Pump();
        var undo = shell.Get<SnackbarHost>("Snackbars").GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible);
        Assert.That(undo.Content, Is.EqualTo("Отменить"));
        Assert.That(Peer(undo).IsKeyboardFocusable(), Is.True);
        Assert.That(Peer(undo).IsEnabled(), Is.True);
    }

    [AvaloniaTest]
    public async Task UndoOverTheOpenQueueSheet_IsReachableByTouchAndByTheScreenReader()
    {
        await using var shell = ShellHarness.Create(tracks: 4);
        shell.StartAlbum();
        QueueSheetViewTests.OpenQueue(shell);
        var second = shell.Queue.Rows.Where(r => r.IsUpcoming).ElementAt(1);
        shell.Click(shell.Get<Control>("QueueRow" + second.EntryId).GetVisualDescendants().OfType<Button>().First(b => b.Name == "QueueRowMenu"));
        ShellHarness.PumpUntil(() => shell.View.LastQueueRowMenu is not null);
        shell.Click(QueueSheetViewTests.MenuButtons(shell).Single(b => b.Name == "QueueRemove"));
        ShellHarness.PumpUntil(() => shell.Snackbars.Current?.Operation is not null);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(250));
        Assert.That(shell.View.Sheets.IsOpen, Is.True);
        Assert.That(shell.Session.Queue.Entries.Select(e => e.EntryId), Does.Not.Contain(second.EntryId));

        var host = shell.Get<SnackbarHost>("Snackbars");
        var undo = host.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible);

        // The snackbar has its own surface over the sheet: an inverse colour, a shadow, legible text and action.
        var surface = Color(host.Background);
        var sheet = shell.View.Sheets.GetVisualDescendants().OfType<BottomSheet>().First();
        Assert.That(surface.Contrast(Color(sheet.Background)), Is.GreaterThanOrEqualTo(3), "it stands out from the sheet");
        Assert.That(Color(host.GetVisualDescendants().OfType<TextBlock>().First(t => t.Text == "Убрано из очереди").Foreground).Contrast(surface), Is.GreaterThanOrEqualTo(4.5));
        Assert.That(Color(undo.Foreground).Contrast(surface), Is.GreaterThanOrEqualTo(4.5));
        Assert.That(host.CornerRadius.TopLeft, Is.GreaterThan(0));
        Assert.That(host.Margin.Left, Is.GreaterThanOrEqualTo(8));
        var footer = shell.View.Sheets.Current!.Footer!;
        Assert.That(shell.BoundsInWindow(host).Bottom, Is.LessThanOrEqualTo(shell.BoundsInWindow(footer).Top - 8 + .5), "above the footer, not on it");
        Assert.That(Descendants(Peer(shell.View)).Select(p => p.GetName()), Does.Contain("Отменить"), "the modal tree exposes the snackbar");
        shell.Tap(undo);
        ShellHarness.PumpUntil(() => shell.Session.Queue.Entries.Any(e => e.EntryId == second.EntryId));

        Assert.That(shell.Session.Queue.Entries.Select(e => e.EntryId), Does.Contain(second.EntryId));
        Assert.That(shell.View.Sheets.IsOpen, Is.True);
    }

    private static PocketMusic.Core.Presentation.Color.Rgb Color(Avalonia.Media.IBrush? brush)
    {
        var color = ((Avalonia.Media.ISolidColorBrush)brush!).Color;
        return PocketMusic.Core.Presentation.Color.Rgb.FromBytes(color.R, color.G, color.B);
    }

    [AvaloniaTest]
    public async Task SuccessiveBack_ClosesTheRowMenuTheSheetAndNowPlaying_ThenTheAppGoesBackWhilePlaying()
    {
        await using var shell = ShellHarness.Create(tracks: 4);
        shell.StartAlbum();
        QueueSheetViewTests.OpenQueue(shell);
        var second = shell.Queue.Rows.Where(r => r.IsUpcoming).ElementAt(1);
        shell.Click(shell.Get<Control>("QueueRow" + second.EntryId).GetVisualDescendants().OfType<Button>().First(b => b.Name == "QueueRowMenu"));
        ShellHarness.PumpUntil(() => shell.View.IsQueueRowMenuOpen);
        Assert.That(shell.View.IsQueueRowMenuOpen, Is.True);

        Assert.That(shell.View.HandleBack(), Is.True);
        shell.Pump();
        Assert.That(shell.View.IsQueueRowMenuOpen, Is.False, "the menu closes first");
        Assert.That(shell.View.Sheets.IsOpen, Is.True, "the sheet under it stays");

        Assert.That(shell.View.HandleBack(), Is.True);
        shell.Pump();
        Assert.That(shell.View.Sheets.IsOpen, Is.False);
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.True);

        Assert.That(shell.View.HandleBack(), Is.True);
        shell.View.FinishTransitions();
        shell.Pump();
        Assert.That(shell.Shell.IsNowPlayingOpen, Is.False);
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
        Assert.That(shell.Lifecycle.Moves, Is.Zero);

        Assert.That(shell.View.HandleBack(), Is.True, "on the root of «Главная» the app goes to the background");
        Assert.That(shell.Lifecycle.Moves, Is.EqualTo(1));
        Assert.That(shell.Session.IsPlaying, Is.True, "playback goes on");
        Assert.That(shell.Playback.Calls.Where(c => c.StartsWith("Pause") || c.StartsWith("Stop")), Is.Empty);
    }

    private static IEnumerable<AutomationPeer> Descendants(AutomationPeer peer) =>
        peer.GetChildren().SelectMany(child => Descendants(child).Prepend(child));

    private static AutomationPeer Peer(Control control) => ControlAutomationPeer.CreatePeerForElement(control);
}
