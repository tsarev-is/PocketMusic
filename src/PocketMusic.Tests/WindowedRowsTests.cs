using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests;

/// <summary>
/// The column that builds only the rows around the visible part.
/// </summary>
public sealed class WindowedRowsTests
{
    private static WindowedRow Row(int number, string version = "1") =>
        new("row" + number, version, () => new Border { Tag = number, Height = number % 3 == 0 ? 120 : 60 });

    private static (WindowedRows Rows, ScrollViewer Scroll, Window Window) Show(int count)
    {
        var rows = new WindowedRows();
        rows.SetRows(Enumerable.Range(0, count).Select(i => Row(i)).ToList());
        var scroll = new ScrollViewer { Content = new StackPanel { Children = { new Border { Height = 40 }, rows } } };
        rows.ShiftedAbove += shift => scroll.Offset = scroll.Offset.WithY(scroll.Offset.Y + shift);
        var window = DesignTestApp.Show(scroll);
        Pump(window);
        return (rows, scroll, window);
    }

    private static void Pump(Window window)
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
    }

    [AvaloniaTest]
    public void OnlyTheRowsAroundTheVisiblePartExist()
    {
        var (rows, scroll, window) = Show(2000);
        Assert.That(rows.Children, Has.Count.InRange(10, 45));

        scroll.Offset = new Vector(0, 60_000);
        Pump(window);

        Assert.That(rows.Children, Has.Count.InRange(10, 45));
        var shown = rows.Children.Where(row => row.TranslatePoint(default, scroll) is { } at && at.Y < 800 && at.Y + row.Bounds.Height > 0).ToList();
        Assert.That(shown.Sum(row => row.Bounds.Height), Is.GreaterThanOrEqualTo(800), "no hole in the visible part");
        Assert.That(rows.Children.Select(row => (int)row.Tag!), Is.Ordered, "the screen reader goes through them in order");
        window.Close();
    }

    [AvaloniaTest]
    public void ARowThatComesBackIsTheSameControl_AndOnlyTheLastOnesAreKept()
    {
        var (rows, scroll, window) = Show(2000);
        var first = rows.ControlOf("row0")!;
        scroll.Offset = new Vector(0, 1500);
        Pump(window);
        Assert.That(rows.ControlOf("row0"), Is.Null);
        Assert.That(first.IsVisible, Is.False);

        scroll.Offset = default;
        Pump(window);
        Assert.That(rows.ControlOf("row0"), Is.SameAs(first));
        Assert.That(first.IsEffectivelyVisible, Is.True);
        Assert.That(rows.Children.Select(row => (int)row.Tag!), Is.Ordered);
        Assert.That(rows.GetVisualChildren().OfType<Border>().Where(row => row.IsVisible), Is.EqualTo(rows.Children), "the screen reader reads the tree");

        for (var y = 0; y < 20_000; y += 400)
        {
            scroll.Offset = new Vector(0, y);
            Pump(window);
        }

        Assert.That(first.GetVisualParent(), Is.Null);
        Assert.That(rows.GetVisualChildren().Count(), Is.LessThan(90));
        window.Close();
    }

    [AvaloniaTest]
    public void ARowPutAsideIsBuiltAnewWhenItShowsSomethingElse()
    {
        var (rows, scroll, window) = Show(200);
        var first = rows.ControlOf("row0")!;
        scroll.Offset = new Vector(0, 3000);
        Pump(window);
        rows.SetRows(Enumerable.Range(0, 200).Select(i => Row(i, i == 0 ? "2" : "1")).ToList());
        scroll.Offset = default;
        Pump(window);

        Assert.That(rows.ControlOf("row0"), Is.Not.Null.And.Not.SameAs(first));
        window.Close();
    }

    [AvaloniaTest]
    public void TheRowsBelowAreBuiltWhileTheListStandsStill()
    {
        var (rows, _, window) = Show(500);
        var before = rows.Children.Count;
        ShellHarness.RunUntil(() => rows.Children.Count > before + 10);
        ShellHarness.Wait(TimeSpan.FromSeconds(2));
        Assert.That(rows.Children, Has.Count.LessThan(60), "a few screens, not the whole list");
        window.Close();
    }

    [AvaloniaTest]
    public void ScrollingUpOverUnknownRowsMovesNothingUnderTheFinger()
    {
        var (rows, scroll, window) = Show(500);
        scroll.Offset = new Vector(0, 20_000);
        Pump(window);

        for (var step = 0; step < 30; step++)
        {
            var row = rows.Children.First(r => r.TranslatePoint(default, scroll) is { Y: > 100 });
            var before = row.TranslatePoint(default, scroll)!.Value.Y;
            scroll.Offset = scroll.Offset.WithY(scroll.Offset.Y - 150);
            Pump(window);
            Assert.That(row.TranslatePoint(default, scroll)!.Value.Y, Is.EqualTo(before + 150).Within(1), "step " + step);
        }

        window.Close();
    }

    [AvaloniaTest]
    public void ANewListKeepsTheControlsOfTheRowsThatDidNotChange()
    {
        var (rows, _, window) = Show(100);
        var kept = rows.ControlOf("row1");
        var changed = rows.ControlOf("row2");
        rows.SetRows(Enumerable.Range(0, 100).Where(i => i != 0).Select(i => Row(i, i == 2 ? "2" : "1")).ToList());
        Pump(window);

        Assert.That(rows.ControlOf("row0"), Is.Null);
        Assert.That(rows.ControlOf("row1"), Is.SameAs(kept));
        Assert.That(rows.ControlOf("row2"), Is.Not.Null.And.Not.SameAs(changed));
        Assert.That(rows.TopOf("row2"), Is.EqualTo(60));
        Assert.That(rows.Children.Select(row => (int)row.Tag!), Is.Ordered);
        window.Close();
    }

    [AvaloniaTest]
    public void AnotherOrderMovesTheControlsThatStayed()
    {
        var (rows, _, window) = Show(100);
        var kept = rows.ControlOf("row5");
        rows.SetRows(Enumerable.Range(0, 100).Select(i => i == 5 ? Row(1) : i == 1 ? Row(5) : Row(i)).ToList());
        Pump(window);

        Assert.That(rows.ControlOf("row5"), Is.SameAs(kept));
        Assert.That(rows.Children.Take(6).Select(row => (int)row.Tag!), Is.EqualTo(new[] { 0, 5, 2, 3, 4, 1 }));
        window.Close();
    }
}
