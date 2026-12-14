using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Acquisition;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Library;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.LibraryUi;

/// <summary>
/// The button «Загрузки» in the header of «Библиотека».
/// </summary>
public sealed partial class LibraryScreenTests
{
    [AvaloniaTest]
    [TestCase(1)]
    [TestCase(1.5)]
    [TestCase(2)]
    public async Task TheHeaderLeadsToTheDownloadsAndCountsWhatWaitsForTheOwner(double scale)
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        foreach (var id in new[] { "a", "b" })
        {
            var (job, _) = await downloads.Store.EnqueueAsync(new(DownloadKind.Track, DownloadHarness.Item(id, "Song " + id)));
            await downloads.Store.ApplyAsync(job, DownloadTrigger.Fail, DownloadReason.Blocked);
        }

        await downloads.Store.EnqueueAsync(new(DownloadKind.Track, DownloadHarness.Item("c", "Song c")));
        DownloadsViewModel? model = null;
        await using var h = Start(scale: scale, configureRoots: (host, _) =>
            host.AddDownloads(model = new(downloads.Coordinator, host.Navigator, host.Settings, downloads.Library.Storage, time: downloads.Library.Time)));
        using var owned = model!;
        var screen = Screen(h);
        var button = h.Get<Button>("DownloadsButton");
        var badge = h.Get<Border>("DownloadsBadge");

        // Nobody opened the page yet.
        ShellHarness.RunUntil(() => badge.IsVisible);
        h.Pump();
        Assert.That((((TextBlock)badge.Child!).Text, AutomationProperties.GetName(button)), Is.EqualTo(("2", "Загрузки, требуют внимания 2")));
        var target = h.BoundsInWindow(button);
        var more = h.BoundsInWindow(screen.GetVisualDescendants().OfType<Button>().First(b => b.IsEffectivelyVisible && AutomationProperties.GetName(b) == "Ещё"));
        var title = h.BoundsInWindow(screen.GetVisualDescendants().OfType<TextBlock>().First(t => t.Name == "LibraryTitle"));
        Assert.Multiple(() =>
        {
            Assert.That(target.Size, Is.EqualTo(new Size(48, 48)));
            Assert.That(more.Size, Is.EqualTo(new Size(48, 48)));
            Assert.That((target.Right, target.Y), Is.EqualTo((more.X, more.Y)), "to the left of the menu");
            Assert.That(title.Right, Is.LessThanOrEqualTo(target.X));
            Assert.That(h.BoundsInWindow(badge).Height, Is.EqualTo(16));
        });

        // The number grows, goes over the limit and leaves: nothing around it moves.
        var places = Places();
        foreach (var (count, text) in new[] { (99, "99"), (120, "99+"), (0, "0") })
        {
            model!.AttentionCount = count;
            h.Pump();
            Assert.That(((TextBlock)badge.Child!).Text, Is.EqualTo(text));
            Assert.That(badge.IsVisible, Is.EqualTo(count > 0));
            Assert.That(Places(), Is.EqualTo(places), text);
            if (count > 0)
            {
                var circle = h.BoundsInWindow(badge);
                Assert.That(target.Contains(circle.TopLeft) && target.Contains(circle.BottomRight), Is.True, "inside the target of the button");
            }
        }

        Assert.That(AutomationProperties.GetName(button), Is.EqualTo("Загрузки"));
        var view = h.Shell.SelectedTab.Stack.Top.View;
        h.Tap(button);
        h.View.FinishTransitions();
        h.Pump();
        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new DownloadsRef()));
        Assert.That(h.Get<Control>("Downloads").IsEffectivelyVisible, Is.True);
        h.Click("DownloadsBack");
        h.View.FinishTransitions();
        Assert.That(h.Shell.SelectedTab.Stack.Top.View, Is.SameAs(view));
        Assert.That(button.IsEffectivelyVisible, Is.True);

        // A page of the library has its own header.
        h.Navigator.Open(new ArtistRef(1));
        h.View.FinishTransitions();
        h.Pump();
        Assert.That(Screen(h).GetVisualDescendants().OfType<DownloadsButton>(), Is.Empty);

        // The header and the sections under it; the shelves below may still be reading.
        List<Rect> Places() => screen.GetVisualDescendants().OfType<Control>().Where(c => c is RootHeader or ChipStrip)
            .SelectMany(part => part.GetVisualDescendants().OfType<Control>().Prepend(part))
            .Where(c => c.IsEffectivelyVisible && c != badge && !badge.IsVisualAncestorOf(c)).Select(h.BoundsInWindow).ToList();
    }
}
