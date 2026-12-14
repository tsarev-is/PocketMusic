using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests;

/// <summary>
/// The rows of a virtualized list that stay in the tree while they are out of sight.
/// </summary>
public sealed class RecycledRowsTests
{
    private sealed record Item(int Number, string Text = "", bool Kept = true);

    private sealed class Scene
    {
        public List<int> Built { get; } = [];

        public ObservableCollection<Item> Items { get; }

        public KeptRowsList List { get; }

        public Window Window { get; }

        public ScrollViewer Scroll => List.GetVisualDescendants().OfType<ScrollViewer>().First();

        public RecyclingRowsPanel Panel => (RecyclingRowsPanel)List.ItemsPanelRoot!;

        public Scene(int count)
        {
            Items = new(Enumerable.Range(0, count).Select(i => new Item(i)));
            List = new KeptRowsList(item => ((Item)item).Kept)
            {
                ItemsSource = Items,
                ItemTemplate = new FuncDataTemplate<Item>((item, _) =>
                {
                    if (item is null) return null;
                    Built.Add(item.Number);
                    return new Border { Tag = item, Height = 60 };
                }),
            };
            Window = DesignTestApp.Show(List);
            Pump();
        }

        public void Pump()
        {
            for (var i = 0; i < 4; i++)
            {
                Dispatcher.UIThread.RunJobs();
                Window.UpdateLayout();
            }
        }

        public Border? Row(int number) => List.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(row => row.Tag is Item item && item.Number == number && row.IsEffectivelyVisible);

        public void ScrollTo(double y)
        {
            Scroll.Offset = new Vector(0, y);
            Pump();
        }
    }

    [AvaloniaTest]
    public void ARowIsBuiltOnceForItsItemAndComesBackTheSame()
    {
        var scene = new Scene(40);
        var first = scene.Row(0)!;
        scene.ScrollTo(1500);
        Assert.That(scene.Row(0), Is.Null);
        Assert.That(first.IsAttachedToVisualTree(), Is.True, "its styles stay");

        scene.ScrollTo(0);
        Assert.That(scene.Row(0), Is.SameAs(first));
        Assert.That(scene.Built.Count(number => number == 0), Is.EqualTo(1));
        scene.Window.Close();
    }

    [AvaloniaTest]
    public void TheRowsStandInTheOrderOfTheListAfterEveryMove()
    {
        var scene = new Scene(300);
        foreach (var y in new[] { 60, 600, 5000, 4700, 300, 0, 900 })
        {
            scene.ScrollTo(y);
            var shown = scene.Panel.GetVisualChildren().OfType<RowPlace>().Where(place => place.IsVisible)
                .Select(place => ((Item)place.Kept!.Tag!).Number).ToList();
            Assert.That(shown, Is.Ordered, "at " + y);
            Assert.That(shown, Is.Unique);
        }

        scene.Window.Close();
    }

    [AvaloniaTest]
    public void ALongListKeepsABoundedNumberOfRows()
    {
        var scene = new Scene(3000);
        for (var y = 0; y < 60_000; y += 600)
        {
            scene.ScrollTo(y);
        }

        var places = scene.Panel.GetVisualChildren().OfType<RowPlace>().ToList();
        Assert.That(places, Has.Count.LessThan(90));
        Assert.That(scene.List.GetVisualDescendants().OfType<Border>().Count(row => row.Tag is Item), Is.LessThan(90));

        // A row let go long ago is built anew for its own item.
        scene.ScrollTo(0);
        Assert.That(scene.Row(0), Is.Not.Null);
        Assert.That(scene.Built.Count(number => number == 0), Is.EqualTo(2));
        scene.Window.Close();
    }

    [AvaloniaTest]
    public void ARowBuiltAheadIsTheOneShown_AlsoWhenThePanelHasAnEmptyPlace()
    {
        var scene = new Scene(3000);
        // Far enough for the first rows to be let go: the panel keeps their empty places.
        for (var y = 0; y < 12_000; y += 600)
        {
            scene.ScrollTo(y);
        }

        var before = scene.Built.Count;
        ShellHarness.RunUntil(() => scene.Built.Count >= before + 10);
        var ahead = scene.Built.Skip(before).ToList();
        scene.ScrollTo(scene.Scroll.Offset.Y + 600);

        Assert.That(ahead.Count(number => scene.Row(number) is not null), Is.GreaterThanOrEqualTo(5));
        Assert.That(scene.Built, Is.Unique, "no row is built twice");
        scene.Window.Close();
    }

    [AvaloniaTest]
    public void EqualItemsHaveRowsOfTheirOwn()
    {
        var scene = new Scene(0);
        foreach (var number in new[] { 1, 1, 2, 3 })
        {
            scene.Items.Add(new Item(number));
        }

        scene.Pump();
        scene.Items.RemoveAt(0);
        scene.Items.Add(new Item(4));
        scene.Pump();
        var shown = scene.Panel.GetVisualChildren().OfType<RowPlace>().Where(place => place.IsVisible).Select(place => ((Item)place.Kept!.Tag!).Number);
        Assert.That(shown, Is.EqualTo(new[] { 1, 2, 3, 4 }));
        scene.Window.Close();
    }

    [AvaloniaTest]
    public void AnItemThatLeavesOrChangesTakesItsRowWithIt()
    {
        var scene = new Scene(40);
        var changed = scene.Row(1)!;
        var hidden = scene.Row(0)!;
        scene.Items[1] = new Item(1, "changed");
        scene.Pump();
        Assert.That(changed.GetVisualParent(), Is.Null);
        Assert.That(((Item)scene.Row(1)!.Tag!).Text, Is.EqualTo("changed"));

        scene.ScrollTo(1500);
        scene.Items.RemoveAt(0);
        scene.Pump();
        Assert.That(hidden.GetVisualParent(), Is.Null, "a row out of sight goes too");
        scene.ScrollTo(0);
        Assert.That(((Item)scene.Row(1)!.Tag!).Text, Is.EqualTo("changed"));
        scene.Window.Close();
    }

    [AvaloniaTest]
    public void AnItemWhoseRowReadsMoreThanTheItemIsBuiltEachTime()
    {
        var scene = new Scene(40);
        scene.Items[0] = new Item(0, "header", Kept: false);
        scene.Pump();
        var header = scene.Row(0)!;
        scene.ScrollTo(1500);
        Assert.That(header.GetVisualParent(), Is.Null);
        scene.ScrollTo(0);
        Assert.That(scene.Row(0), Is.Not.Null.And.Not.SameAs(header));
        scene.Window.Close();
    }

    [AvaloniaTest]
    public void TheRowsBelowAreBuiltWhileTheListStandsStill()
    {
        var scene = new Scene(300);
        var before = scene.Built.Count;
        ShellHarness.RunUntil(() => scene.Built.Count >= before + 10);
        ShellHarness.Wait(TimeSpan.FromSeconds(1));
        Assert.That(scene.Built, Has.Count.LessThan(60), "a screen or two, not the whole list");
        scene.Window.Close();
    }
}
