using Avalonia.Headless.NUnit;
using PocketMusic.DesignSystem;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests;

/// <summary>
/// Updates of the screen wait until the lists stand still.
/// </summary>
public sealed class ScrollActivityTests
{
    [AvaloniaTest]
    public void AnUpdateRunsAtOnceWhileNothingMoves()
    {
        var done = 0;
        new ScrollActivity().AtRest("key", () => done++);
        Assert.That(done, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public void AMovingListGetsTheLatestUpdateOnceWhenItStops()
    {
        var activity = new ScrollActivity();
        var shown = new List<string>();
        activity.Moved();
        activity.AtRest("downloads", () => shown.Add("10 %"));
        activity.AtRest("downloads", () => shown.Add("20 %"));
        activity.AtRest("home", () => shown.Add("home"));
        Assert.That(activity.IsActive, Is.True);
        Assert.That(shown, Is.Empty);

        ShellHarness.RunUntil(() => shown.Count > 0);
        Assert.That(activity.IsActive, Is.False);
        Assert.That(shown, Is.EquivalentTo(new[] { "20 %", "home" }));

        activity.AtRest("downloads", () => shown.Add("30 %"));
        Assert.That(shown[^1], Is.EqualTo("30 %"));
    }
}
