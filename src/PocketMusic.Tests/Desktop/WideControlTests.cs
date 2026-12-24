using Avalonia;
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

    private static PictureHeading Heading()
    {
        var heading = new PictureHeading(new Border { Width = 220, Height = 220 });
        heading.Details.Children.Add(new TextBlock { Text = "Rust & Honey" });
        return heading;
    }

    private static List<string?> Texts(TrackRow row) =>
        row.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(text => text.Text).ToList();

    private static BottomSheet Menu(SheetHost host)
    {
        var menu = ActionMenu.Create("Honey", "The Copper Foxes", null,
            [[new MenuAction("Play next", Icons.SkipNext, () => null), new MenuAction("Add to queue", Icons.QueueMusic, () => null)]], host, new SnackbarQueue(TimeProvider.System, null!));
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
