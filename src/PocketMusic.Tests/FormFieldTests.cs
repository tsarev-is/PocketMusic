using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Search;

namespace PocketMusic.Tests;

public sealed class FormFieldTests
{
    [AvaloniaTest]
    [TestCase(true, 1)]
    [TestCase(false, 1.5)]
    public void FieldsUseTheNextSurfaceAndKeepTheirSizeOnFocusAndError(bool dark, double scale)
    {
        var theme = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        var name = new TextBox { PlaceholderText = "Title" };
        var description = new TextBox { AcceptsReturn = true, Text = "First\nSecond\nThird" };
        var search = new SearchField(() => { }, () => { });
        var sheet = new BottomSheet(Ui.Text("Title"), description);
        var window = DesignTestApp.Show(new StackPanel { Children = { name, search, sheet } }, theme, new DesignControlTests.Font(scale));
        try
        {
            Assert.That(name.Bounds.Height, Is.EqualTo(48));
            Assert.That(name.VerticalContentAlignment, Is.EqualTo(VerticalAlignment.Center));
            Assert.That(name.CornerRadius, Is.EqualTo(window.FindResource("Radius.Hero")));
            Assert.That(name.Background, Is.EqualTo(window.FindResource(theme, "Surface2")));
            Assert.That(description.Background, Is.EqualTo(window.FindResource(theme, "Surface3")));
            Assert.That(description.TextWrapping, Is.EqualTo(TextWrapping.Wrap));
            Assert.That(description.Bounds.Height, Is.GreaterThan(48));
            Assert.That(search.Background, Is.EqualTo(name.Background));
            Assert.That(search.Box.Background, Is.EqualTo(Brushes.Transparent));
            Assert.That(search.Bounds.Height, Is.EqualTo(48));
            var defaultHint = search.Box.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PART_Placeholder");
            Assert.That(defaultHint.IsEffectivelyVisible && defaultHint.Opacity > 0, Is.False);
            var hint = search.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "SearchPlaceholder");
            Assert.That(hint.TranslatePoint(new Point(hint.Bounds.Width, 0), search)!.Value.X, Is.LessThanOrEqualTo(search.Bounds.Width - 12));
            search.Box.Focus();
            window.UpdateLayout();
            var inner = search.Box.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderElement");
            Assert.That(inner.Background, Is.EqualTo(Brushes.Transparent));
            Assert.That(inner.BorderThickness, Is.EqualTo(new Thickness(0)));
            name.Focus();
            window.UpdateLayout();
            var border = name.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderElement");
            Assert.That(border.Background, Is.EqualTo(name.Background));
            Assert.That(border.BorderBrush, Is.EqualTo(window.FindResource(theme, "Accent")));
            Assert.That(border.BorderThickness, Is.EqualTo(new Thickness(1)));
            name.Classes.Add("error");
            Assert.That(border.BorderBrush, Is.EqualTo(window.FindResource(theme, "State.Error")));
            name.Classes.Remove("error");
            Assert.That(border.BorderBrush, Is.EqualTo(window.FindResource(theme, "Accent")));
            name.Text = "Name";
            window.UpdateLayout();
            var text = name.GetVisualDescendants().OfType<TextPresenter>().Single();
            Assert.That(text.TranslatePoint(new Rect(text.Bounds.Size).Center, name)!.Value.Y, Is.EqualTo(24).Within(1));
            Assert.That(name.Bounds.Height, Is.EqualTo(48));
        }
        finally { window.Close(); }
    }
}
