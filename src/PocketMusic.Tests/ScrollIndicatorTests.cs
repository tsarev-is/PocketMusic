using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Styling;
using Avalonia.VisualTree;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests;

/// <summary>
/// The one scroll bar of the app: a thin line over the content in every scroller, without anything a page has to do for it.
/// </summary>
public sealed class ScrollIndicatorTests
{
    /// <summary>
    /// Tells whether the vertical line of a scroller is on the screen.
    /// </summary>
    /// <param name="scroller">
    /// The scroller.
    /// </param>
    /// <returns>
    /// <see langword="true"/> while the content moves and for a moment after.
    /// </returns>
    internal static bool Shown(ScrollViewer scroller) =>
        scroller.GetVisualDescendants().OfType<ScrollIndicator>().Any(line => line.IsShown && line.TemplatedParent == Bar(scroller, Orientation.Vertical));

    private static ScrollIndicator Line(ScrollViewer scroller, Orientation orientation) => Bar(scroller, orientation).GetVisualDescendants().OfType<ScrollIndicator>().Single();

    private static ScrollBar Bar(ScrollViewer scroller, Orientation orientation) =>
        scroller.GetVisualDescendants().OfType<ScrollBar>().Single(bar => bar.TemplatedParent == scroller && bar.Orientation == orientation);

    private static IEnumerable<Func<Control>> Scrollers()
    {
        static Button Row(int i) => new() { Content = "Строка " + i, Height = 48, HorizontalAlignment = HorizontalAlignment.Stretch };
        var rows = Enumerable.Range(1, 60).ToList();
        yield return () =>
        {
            var panel = new StackPanel();
            panel.Children.AddRange(rows.Select(Row));
            return new ScrollViewer { Content = panel };
        };
        yield return () => new ListBox { ItemsSource = rows.Select(Row).ToList(), Padding = new Thickness(0) };
        yield return () =>
        {
            var panel = new StackPanel();
            panel.Children.AddRange(rows.Select(Row));
            return new BottomSheet(Ui.Text("Лист"), panel) { MaxHeight = 400 };
        };
    }

    [AvaloniaTest]
    public void EveryScrollerHasTheSameThinLine_OnlyWhileItMoves_AndNothingUnderItIsLost()
    {
        foreach (var make in Scrollers())
        {
            var control = make();
            var window = DesignTestApp.Show(control, ThemeVariant.Dark);
            try
            {
                var scroller = control as ScrollViewer ?? control.GetVisualDescendants().OfType<ScrollViewer>().First();
                var bar = Bar(scroller, Orientation.Vertical);
                var line = Line(scroller, Orientation.Vertical);
                Assert.That(scroller.Extent.Height, Is.GreaterThan(scroller.Viewport.Height), control.GetType().Name);
                Assert.That(bar.GetVisualDescendants().OfType<RepeatButton>(), Is.Empty, "no arrows and no pages to press");
                Assert.That((line.IsShown, line.Opacity), Is.EqualTo((false, 0d)), "nothing at rest");
                Assert.That(bar.Bounds.Width, Is.LessThanOrEqualTo(8));
                Assert.That(scroller.Viewport.Width, Is.EqualTo(scroller.Bounds.Width), "the content keeps its width");

                scroller.Offset = new Vector(0, 200);
                window.UpdateLayout();
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Assert.That((line.IsShown, line.Opacity), Is.EqualTo((true, 1d)));
                var edge = bar.TranslatePoint(new Point(bar.Bounds.Width / 2, bar.Bounds.Height / 2), window)!.Value;
                Assert.That(window.GetVisualsAt(edge, v => v is Avalonia.Input.InputElement { IsHitTestVisible: true }).Any(v => v == bar || bar.IsVisualAncestorOf(v)), Is.False, "a touch at the edge belongs to the row");

                ShellHarness.RunUntil(() => !line.IsShown && line.Opacity == 0);
            }
            finally { window.Close(); }
        }
    }

    [AvaloniaTest]
    public void AListThatMovesOnKeepsTheLine_AndWithoutAnimationsItGoesAtOnce()
    {
        var app = (App)Application.Current!;
        var scroller = (ScrollViewer)Scrollers().First()();
        var window = DesignTestApp.Show(scroller);
        try
        {
            app.Motion.Reduce(true);
            var started = System.Diagnostics.Stopwatch.StartNew();
            while (started.Elapsed < ScrollIndicator.Linger * 1.3)
            {
                scroller.Offset += new Vector(0, 5);
                ShellHarness.Wait(TimeSpan.FromMilliseconds(50));
                Assert.That(Shown(scroller), Is.True, "the list still moves");
            }

            ShellHarness.RunUntil(() => !Shown(scroller));
            Assert.That(Line(scroller, Orientation.Vertical).Opacity, Is.Zero);
        }
        finally
        {
            app.Motion.Reduce(false);
            window.Close();
        }
    }
}
