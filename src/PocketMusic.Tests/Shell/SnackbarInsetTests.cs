using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;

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
}
