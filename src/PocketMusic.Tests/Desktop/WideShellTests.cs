using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Desktop;

/// <summary>
/// The layout of a wide window on a computer, and the phone that stays as it is in the same width.
/// </summary>
public sealed class WideShellTests
{
    [TearDown]
    public void TearDown() => HostFeatures.Current = new();

    [AvaloniaTest]
    public async Task AWideWindowOnAComputer_HasTheTabsAtTheSide_AndThePlayerWithItsBarBelow()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Pump();

        var tabs = shell.BoundsInWindow(shell.Get<Border>("TabBar"));
        var mini = shell.BoundsInWindow(shell.Get<Border>("MiniSlot"));
        Assert.Multiple(() =>
        {
            Assert.That(tabs.X, Is.Zero);
            Assert.That(tabs.Height, Is.GreaterThan(tabs.Width));
            Assert.That(mini.Width, Is.EqualTo(1280).Within(.5));
            Assert.That(mini.Bottom, Is.EqualTo(800).Within(.5));
            Assert.That(shell.Get<Button>("MiniPrevious").IsVisible, Is.True);
            Assert.That(shell.Get<Grid>("WidePlayerControls").IsVisible, Is.True);
        });

        // The same window made narrow is the layout of the phone.
        shell.Window.Width = 400;
        shell.Pump();
        tabs = shell.BoundsInWindow(shell.Get<Border>("TabBar"));
        Assert.Multiple(() =>
        {
            Assert.That(tabs.Width, Is.EqualTo(400).Within(.5));
            Assert.That(tabs.Bottom, Is.EqualTo(800).Within(.5));
            Assert.That(shell.Get<Button>("MiniPrevious").IsVisible, Is.False);
            Assert.That(shell.Get<Grid>("WidePlayerControls").IsVisible, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task TheHeaderOfHome_PaintsItsBackdropToTheEdge_AfterTheTabsLeaveTheSide()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Pump();

        var layer = shell.Get<Panel>("HomeHeader").Children.OfType<AmbientBackground>().Single().Children[1];
        Assert.That(shell.BoundsInWindow(layer).X, Is.Zero, "beside the tabs");

        shell.Window.Width = 400;
        shell.Pump();
        Assert.That(shell.BoundsInWindow(layer).X, Is.Zero, "over the tabs");
        Assert.That(shell.BoundsInWindow(layer).Right, Is.EqualTo(400).Within(.5));
    }

    [AvaloniaTest]
    public async Task AWideTurnedPhone_KeepsItsTabsBelow()
    {
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Pump();

        Assert.That(shell.BoundsInWindow(shell.Get<Border>("TabBar")).Width, Is.EqualTo(1280).Within(.5));
        Assert.That(shell.Get<Button>("MiniPrevious").IsVisible, Is.False);
    }

    [AvaloniaTest]
    public async Task ThePlayerOfAComputer_HasNoButtonOfThePhoneForTheOutput()
    {
        HostFeatures.Current = new(IsPhone: false);
        await using var shell = ShellHarness.Create(width: 1280);
        shell.Playback.StartAlbum(2);
        shell.Shell.OpenNowPlaying();
        shell.Pump();
        shell.View.FinishTransitions();
        shell.Pump();

        var view = shell.View.GetVisualDescendants().OfType<NowPlayingView>().Single();
        Assert.That(view.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "OutputButton").IsVisible, Is.False);
        var cover = shell.BoundsInWindow(view.GetVisualDescendants().OfType<Artwork>().First());
        var play = shell.BoundsInWindow(view.GetVisualDescendants().OfType<PlayPauseButton>().First());
        Assert.That(play.X, Is.GreaterThan(cover.Right), "the cover and the controls stand side by side");
    }
}
