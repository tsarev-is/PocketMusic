using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// The tab content gives up the strip a message covers; that work settles: the dispatcher goes idle after a message shows, also when
/// no layout pass follows (a closed window, a page in the background).
/// </summary>
public sealed class SnackbarInsetTests
{
    /// <summary>
    /// Runs the queued work of the dispatcher for at most two seconds.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the dispatcher went idle in time.
    /// </returns>
    private static bool Settles()
    {
        // The public RunJobs runs until the queue is empty, so a job that posts itself again would hang the test; the overload with a
        // token stops it.
        var runJobs = typeof(Dispatcher).GetMethod("RunJobs", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
            | System.Reflection.BindingFlags.Public, [typeof(DispatcherPriority?), typeof(CancellationToken)])
            ?? throw new InvalidOperationException("Dispatcher.RunJobs(priority, token) is not there.");
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        runJobs.Invoke(Dispatcher.UIThread, [null, limit.Token]);
        return !limit.IsCancellationRequested;
    }

    [AvaloniaTest]
    public async Task AMessageOverTheContentSettlesWithoutALayoutPassAndGivesUpOnlyTheCoveredStrip()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.Pump();

        // A first message is laid out and goes.
        var first = new SnackbarMessage("Плейлист создан");
        shell.Snackbars.Show(first);
        shell.Pump();
        shell.Snackbars.Dismiss(first);
        shell.Pump();

        // The next one shows from work that runs no layout pass (an action awaited off the UI thread): the dispatcher still goes idle.
        shell.Snackbars.Show(new SnackbarMessage("Закреплено 9 из 9 · открепите что-нибудь"));
        var content = shell.Get<Avalonia.Controls.DockPanel>("ContentArea");
        var strips = new List<double>();
        for (var i = 0; i < 4; i++)
        {
            // What a job posted by the message does, with no layout pass between the runs.
            shell.View.UpdateSnackbarInset();
            strips.Add(content.Margin.Bottom);
        }

        Assert.That(strips.Distinct().Count(), Is.EqualTo(1), "every update gives the same strip: " + string.Join(", ", strips));
        Assert.That(Settles(), Is.True, "showing the message does not keep the dispatcher busy");
        shell.Pump();
        Assert.That(Settles(), Is.True);

        var message = shell.Get<SnackbarHost>("Snackbars");
        Assert.That(message.IsVisible, Is.True);
        var top = shell.BoundsInWindow(message).Top;
        Assert.That(shell.BoundsInWindow(content).Bottom, Is.EqualTo(top).Within(1), "the content ends where the message begins");
        Assert.That(content.Margin.Bottom, Is.EqualTo(message.Bounds.Height + 8).Within(1), "it gives up the message and its gap, no more");

        // A message that grows (a second line) moves the edge once; without a layout pass nothing grows on its own.
        message.Height = message.Bounds.Height + 20;
        Assert.That(Settles(), Is.True);
        shell.Pump();
        Assert.That(Settles(), Is.True);
        Assert.That(shell.BoundsInWindow(content).Bottom, Is.EqualTo(shell.BoundsInWindow(message).Top).Within(1));
    }

    [AvaloniaTest]
    public async Task ClosingTheShellWhileAMessageShowsLeavesTheDispatcherIdle()
    {
        var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.Pump();
        shell.Snackbars.Show(new SnackbarMessage("Закреплено 9 из 9 · открепите что-нибудь"));
        shell.Pump();

        // The page goes away with the message still on it (the app closes, or the activity is destroyed).
        await shell.DisposeAsync();
        Assert.That(Settles(), Is.True, "no work keeps posting itself after the shell is gone");
    }

    /// <summary>
    /// The offer to subscribe to a shared channel is read whole, and the name of an artist to exclude never costs the undo its size.
    /// </summary>
    [AvaloniaTest]
    public void OffersFitANarrowScreenWithALargeFont([Values("ru", "en")] string language, [Values(1.3, 2)] double scale)
    {
        using var _ = TestLanguage.Use(language);
        using var messages = new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout());
        var snack = new SnackbarHost(messages);
        var window = DesignTestApp.Show(new Avalonia.Controls.Grid { Children = { snack } }, font: new DesignControlTests.Font(scale));
        try
        {
            var channel = new SnackbarMessage(Strings.Downloads_ChannelAsPodcast, ActionLabel: Strings.Podcasts_Subscribe, Action: () => { });
            messages.Show(channel);
            Pump();
            var text = Texts().Single(label => label.Text == channel.Text);
            if (scale < 2)
                Assert.That((IsCut(text), text.TextLayout.TextLines.Count), Is.EqualTo((false, 2)));
            Assert.That(IsCut(Texts().Single(label => label.Text == channel.ActionLabel)), Is.False);
            messages.Dismiss(channel);

            foreach (var (name, isLong) in new[] { ("ABBA", false), ("The Presidents of the United States of America", true) })
            {
                var offer = new SnackbarMessage(Strings.Recommendations_Noted, new DesignBehaviorTests.UndoAction(() => { }),
                    Loc.Format(Strings.Recommendations_ExcludeNamed, name), () => { });
                messages.Show(offer);
                Pump();
                var label = Texts().Single(label => label.Text == offer.ActionLabel);
                Assert.That((IsCut(label), label.TextLayout.TextLines.Count), Is.EqualTo((isLong, 1)));
                Assert.That(Texts().Where(other => other != label).Select(IsCut), Has.Exactly(2).False);
                Assert.That(Texts().Single(other => other.Text == Strings.Undo).TextLayout.TextLines, Has.Count.EqualTo(1));
                var row = snack.GetVisualDescendants().OfType<Avalonia.Controls.Button>().Single(button => button.Name == "SnackbarOffer");
                Assert.That(row.Bounds.Height, Is.EqualTo(48));
                Assert.That(row.Bounds.Right, Is.LessThanOrEqualTo(snack.Bounds.Width));
                messages.Dismiss(offer);
            }
        }
        finally
        {
            window.Close();
        }

        IEnumerable<Avalonia.Controls.TextBlock> Texts() =>
            snack.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Where(label => label.IsEffectivelyVisible);

        static bool IsCut(Avalonia.Controls.TextBlock label) => label.TextLayout.TextLines.Any(line => line.HasCollapsed);

        void Pump()
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }
}
