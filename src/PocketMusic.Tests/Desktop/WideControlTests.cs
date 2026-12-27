using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;

namespace PocketMusic.Tests.Desktop;

/// <summary>
/// The shared controls in the wide window of a computer, and the same ones on a phone.
/// </summary>
public sealed class WideControlTests
{
    private Window? _window;

    [TearDown]
    public void TearDown()
    {
        _window?.Close();
        HostFeatures.Current = new();
    }

    [AvaloniaTest]
    public void AMenuOfAComputer_OpensAtThePointer_AndStaysInTheWindow()
    {
        var host = Host(phone: false);
        Press(new Point(300, 200));
        var menu = Menu(host);
        Assert.That(At(menu, host), Is.EqualTo(new Point(300, 200)));
        host.TryCloseTop();

        Press(new Point(1190, 790));
        menu = Menu(host);
        Assert.That(At(menu, host).X + menu.Bounds.Width, Is.LessThanOrEqualTo(1200));
        Assert.That(At(menu, host).Y + menu.Bounds.Height, Is.LessThanOrEqualTo(800));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void AMenuOfAComputer_RepeatsNoNameOfItsRow_ButSaysWhatTheRowDoesNot(bool tellsMore)
    {
        var host = Host(phone: false);
        Press(new Point(300, 200));
        var menu = Menu(host, tellsMore);

        Assert.That(menu.Header.IsVisible, Is.EqualTo(tellsMore));
        Assert.That(menu.IsKeyboardFocusWithin, Is.True);
        if (!tellsMore)
            Assert.That(AutomationProperties.GetName(menu), Is.EqualTo("Honey, The Copper Foxes"));
    }

    [AvaloniaTest]
    public void ASheetOfAComputer_IsAWindowInTheMiddle_WithAButtonToClose()
    {
        var host = Host(phone: false);
        var sheet = new BottomSheet(new TextBlock { Text = "Sort" }, new TextBlock { Text = "Body" });
        host.Show(sheet);
        Pump();

        var at = At(sheet, host);
        Assert.That(at.X + sheet.Bounds.Width / 2, Is.EqualTo(600).Within(1));
        Assert.That(at.Y + sheet.Bounds.Height / 2, Is.EqualTo(400).Within(1));
        sheet.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "SheetClose").RaiseEvent(new(Button.ClickEvent));
        Assert.That(host.IsOpen, Is.False);
    }

    [AvaloniaTest]
    public void OnAPhone_AMenuComesFromTheBottomEdge_InAnyWidth()
    {
        var host = Host(phone: true);
        Press(new Point(300, 200));
        var menu = Menu(host);
        Assert.That(menu.IsFloating, Is.False);
        Assert.That(menu.Header.IsVisible, Is.True);
        Assert.That(At(menu, host).Y + menu.Bounds.Height, Is.EqualTo(800).Within(.5));
    }

    [AvaloniaTest]
    public void TheTextOfAHeading_StandsBesideThePicture_OnlyOnAWidePageOfAComputer()
    {
        HostFeatures.Current = new(IsPhone: false);
        var heading = Heading();
        Show(heading, 1000);
        Assert.That(heading.Details.Bounds.X, Is.GreaterThanOrEqualTo(220));
        _window!.Width = 420;
        Pump();
        Assert.That(heading.Details.Bounds.Y, Is.GreaterThanOrEqualTo(220), "a narrow window is laid out like the phone");
        _window.Close();

        HostFeatures.Current = new();
        heading = Heading();
        Show(heading, 1000);
        Assert.That(heading.Details.Bounds.Y, Is.GreaterThanOrEqualTo(220));
    }

    [AvaloniaTest]
    public void ATrackOnAWidePage_HasItsAlbumInAColumn()
    {
        HostFeatures.Current = new(IsPhone: false);
        var row = new TrackRow { Model = new("Honey", "The Copper Foxes", "Rust & Honey", TimeSpan.FromMinutes(3)) };
        Show(row, 1000);
        Assert.That(Texts(row), Does.Contain("Rust & Honey").And.Contain("The Copper Foxes"));

        _window!.Width = 420;
        Pump();
        Assert.That(Texts(row), Does.Contain("The Copper Foxes · Rust & Honey").And.Not.Contain("Rust & Honey"));
    }

    [AvaloniaTest]
    public void APageOfSettings_StandsInTheMiddle_WithItsTitle()
    {
        HostFeatures.Current = new(IsPhone: false);
        var row = new Border { Height = 40 };
        var page = PocketMusic.Settings.SettingsLayout.CardPage("Title", row);
        Show(page, 1400);
        var title = page.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "Title");
        Assert.That(row.TranslatePoint(default, page)!.Value.X, Is.EqualTo((1400 - 728) / 2).Within(1));
        Assert.That(row.Bounds.Width, Is.EqualTo(728).Within(1));
        Assert.That(title.TranslatePoint(default, page)!.Value.X, Is.InRange(320, 400));

        _window!.Width = 420;
        Pump();
        Assert.That(row.Bounds.Width, Is.EqualTo(388).Within(1));
    }

    [AvaloniaTest]
    public void OneCardOfAShelf_IsNotStretchedOverTheWindowOfAComputer()
    {
        HostFeatures.Current = new(IsPhone: false);
        var card = new AlbumCard("Album", "Artist", DateTimeOffset.UnixEpoch, TimeProvider.System);
        Show(new Shelf("Recent", [card]), 1000);
        Assert.That(card.Bounds.Width, Is.LessThan(200));
    }

    [AvaloniaTest]
    public void AMouse_SelectsATrackWithCtrl_AndADragOfItQueuesNothing()
    {
        HostFeatures.Current = new(IsPhone: false);
        var row = new TrackRow { Model = new("Honey", "The Copper Foxes", "Rust & Honey", TimeSpan.FromMinutes(3)) };
        int held = 0, queued = 0, played = 0;
        row.HoldRequested += () => held++;
        row.QueueAtEndRequested += () => queued++;
        row.PlayRequested += () => played++;
        Show(row, 1000);

        var at = row.TranslatePoint(new Point(200, row.Bounds.Height / 2), _window!)!.Value;
        Drag(at, at + new Point(600, 0));
        Assert.That((held, queued), Is.EqualTo((0, 0)));

        played = 0;
        _window!.MouseDown(at, MouseButton.Left, RawInputModifiers.Control);
        _window!.MouseUp(at, MouseButton.Left, RawInputModifiers.Control);
        Pump();
        Assert.That((held, played), Is.EqualTo((1, 0)));
    }

    [AvaloniaTest]
    public void AMouse_MovesARowByItsHandle_WithoutWaiting()
    {
        HostFeatures.Current = new(IsPhone: false);
        var panel = new StackPanel { Width = 200, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        for (var i = 0; i < 4; i++) panel.Children.Add(new Border { Height = 50, Background = Avalonia.Media.Brushes.Gray });
        int? moved = null;
        PocketMusic.Library.LibraryDrag.Pin(panel.Children[0], panel, 0, null, to => moved = to, () => { });
        Show(panel, 1000);

        var from = panel.TranslatePoint(new Point(100, 25), _window!)!.Value;
        Drag(from, from + new Point(0, 100));
        Assert.That(moved, Is.EqualTo(2));
    }

    private void Drag(Point from, Point to)
    {
        _window!.MouseDown(from, MouseButton.Left);
        for (var i = 1; i <= 5; i++) _window!.MouseMove(from + (to - from) * i / 5);
        _window!.MouseUp(to, MouseButton.Left);
        Pump();
    }

    [AvaloniaTest]
    public void ThePictureOfAPage_KeepsItsPlaceOnAPhone_AndStandsAtTheLeftInAWideWindow()
    {
        HostFeatures.Current = new(IsPhone: false);
        var picture = new Border { Width = 220, Height = 220, HorizontalAlignment = HorizontalAlignment.Center };
        Show(new PictureHeading(picture), 400);
        Assert.That(picture.TranslatePoint(default, _window!)!.Value.X, Is.EqualTo(90).Within(1));

        _window!.Width = 1200;
        Pump();
        Assert.That(picture.TranslatePoint(default, _window)!.Value.X, Is.EqualTo(0).Within(1));
    }

    [AvaloniaTest]
    public void TheButtonsOfAPageOpenedInANarrowWindow_StandSideBySide_WhenItIsMadeWide()
    {
        HostFeatures.Current = new(IsPhone: false);
        var heading = new HeadingWithButtons();
        Show(new ScrollViewer { Content = new StackPanel { Children = { heading } } }, 400);
        _window!.Width = 1200;
        Pump();

        var (play, shuffle) = ((Button)heading.Playback.Children[0], (Button)heading.Playback.Children[1]);
        foreach (var button in new[] { play, shuffle })
        {
            var label = button.GetVisualDescendants().OfType<TextBlock>().Last();
            Assert.That(button.Bounds.Width, Is.GreaterThan(44 + label.Bounds.Width), label.Text);
        }

        Assert.That(shuffle.Bounds.X, Is.EqualTo(play.Bounds.Right + 8).Within(1));
        var end = shuffle.TranslatePoint(new Point(shuffle.Bounds.Width, 0), _window)!.Value.X;
        Assert.That(heading.After.TranslatePoint(default, _window)!.Value.X, Is.GreaterThanOrEqualTo(end));
    }

    private sealed class HeadingWithButtons : PictureHeading
    {
        private readonly Grid _row = new() { ColumnDefinitions = new("*,Auto") };

        internal HeadingWithButtons() : base(new Border { Width = 220, Height = 220 })
        {
            Playback = PocketMusic.Library.PlaybackButtons.Create(false, _ => { });
            _row.Place(Playback, 0);
            _row.Place(After, 1);
            Details.Children.Add(_row);
        }

        internal Grid Playback { get; }

        internal Button After { get; } = Ui.IconButton(Icons.Favorite, "Like", () => { });

        protected override void Arrange(bool wide)
        {
            _row.ColumnDefinitions[0].Width = wide ? GridLength.Auto : GridLength.Star;
            _row.HorizontalAlignment = wide ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
            PocketMusic.Library.PlaybackButtons.KeepToLabels(Playback, wide);
        }
    }

    [AvaloniaTest]
    public void ASignUnderThePointer_ChangesItsColor_AndGetsNothingBehindIt()
    {
        HostFeatures.Current = new(IsPhone: false);
        var button = Ui.IconButton(Icons.Settings, "Settings", () => { });
        var toggle = new ShuffleButton { Shuffling = true };
        Show(new StackPanel { Styles = { new DesignSystem.Styles.PointerStyles() }, Children = { button, toggle } }, 1200);
        var icon = (PmIcon)toggle.Content!;
        var rest = Color(button, Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty);
        var on = Color(icon, TextBlock.ForegroundProperty);

        Assert.That(Color(button, Avalonia.Controls.Primitives.TemplatedControl.BackgroundProperty), Is.Not.EqualTo(Avalonia.Media.Colors.Transparent),
            "a fill that fades to the white Transparent flashes");

        _window!.MouseMove(button.TranslatePoint(new Point(24, 24), _window!)!.Value);
        Pump();
        Assert.That(button.IsPointerOver, Is.True);
        Assert.That(Color(button, Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty), Is.Not.EqualTo(rest));
        Assert.That(((Avalonia.Media.ISolidColorBrush)button.Presenter!.Background!).Color.A, Is.Zero);

        _window!.MouseMove(toggle.TranslatePoint(new Point(24, 24), _window!)!.Value);
        Pump();
        Assert.That(Color(icon, TextBlock.ForegroundProperty), Is.EqualTo(on), "it keeps the accent that says it is on");
        Assert.That(on, Is.Not.EqualTo(rest));
    }

    // Without the transition that may still run.
    private static Avalonia.Media.Color Color(AvaloniaObject control, StyledProperty<Avalonia.Media.IBrush?> property) =>
        ((Avalonia.Media.ISolidColorBrush)control.GetBaseValue(property).Value!).Color;

    private static PictureHeading Heading()
    {
        var heading = new PictureHeading(new Border { Width = 220, Height = 220 });
        heading.Details.Children.Add(new TextBlock { Text = "Rust & Honey" });
        return heading;
    }

    private static List<string?> Texts(TrackRow row) =>
        row.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text).ToList();

    private static BottomSheet Menu(SheetHost host, bool tellsMore = false)
    {
        var menu = ActionMenu.Create("Honey", "The Copper Foxes", null,
            [[new MenuAction("Play next", Icons.SkipNext, () => null), new MenuAction("Add to queue", Icons.QueueMusic, () => null)]], host, new SnackbarQueue(TimeProvider.System, null!),
            tellsMore: tellsMore);
        host.Show(menu);
        Pump();
        return menu;
    }

    private static Point At(BottomSheet sheet, SheetHost host) => sheet.TranslatePoint(default, host)!.Value;

    private SheetHost Host(bool phone)
    {
        HostFeatures.Current = new(IsPhone: phone);
        var host = new SheetHost { Page = new Border { Background = Avalonia.Media.Brushes.Gray } };
        Show(host, 1200);
        return host;
    }

    private void Press(Point at)
    {
        _window!.MouseDown(at, MouseButton.Left);
        _window!.MouseUp(at, MouseButton.Left);
        Pump();
    }

    private void Show(Control content, double width)
    {
        _window = new Window { Width = width, Height = 800, Content = content };
        _window.Show();
        Pump();
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }
}
