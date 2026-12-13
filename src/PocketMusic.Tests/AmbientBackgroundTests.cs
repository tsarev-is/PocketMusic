using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Styling;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests;

/// <summary>
/// The backdrop of the screens: readable for every cover, quiet at its lower edge, and the colors of the latest cover win.
/// </summary>
public sealed class AmbientBackgroundTests
{
    private static ArtworkPalette Palette(Oklch first, Oklch second) => new(new(first.InGamut(), .4), new(second.InGamut(), .3));

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void EveryTextRoleIsReadable_OnTheBackdropAndOnACardOverIt(bool dark)
    {
        var theme = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        var app = Application.Current!;
        Color Read(string key) => ((ISolidColorBrush)app.FindResource(theme, key)!).Color;
        static Rgb Solid(Color color) => Rgb.FromBytes(color.R, color.G, color.B);
        var card = Read("Surface.Card");
        Assert.That(AmbientBackdrop.Of(null, dark).Base.Packed, Is.EqualTo(Solid(Read("Bg.Base")).Packed));

        for (var hue = 0; hue < 360; hue += 15)
        {
            foreach (var lightness in new[] { .2, .5, .9 })
            {
                var radians = hue * Math.PI / 180;
                var palette = Palette(new(lightness, .3, radians), new(1 - lightness, .2, radians + 2));
                var backdrop = AmbientBackdrop.Of(palette, dark);
                var inks = new[] { "Text.Primary", "Text.Secondary", "Text.Tertiary", "State.Error", "State.Warning", "State.Success", "Accent.Default" }
                    .Select(role => (role, Solid(Read(role)))).Append(("accent of the cover", AccentResolver.Resolve(palette, dark))).ToArray();
                for (var x = 0d; x <= 1; x += .1)
                {
                    for (var y = 0d; y <= 1; y += .1)
                    {
                        var plain = backdrop.At(x, y);
                        var veiled = plain.Mix(Solid(card), card.A / 255d);
                        foreach (var (role, ink) in inks)
                        {
                            // Half a level of rounding is all that separates the sum from the screen.
                            Assert.That(ink.Contrast(plain), Is.GreaterThanOrEqualTo(4.5), $"{role} at {x:0.0};{y:0.0}, hue {hue}");
                            Assert.That(ink.Contrast(veiled), Is.GreaterThanOrEqualTo(4.5), $"{role} on a card at {x:0.0};{y:0.0}, hue {hue}");
                        }
                    }
                }
            }
        }
    }

    [Test]
    public void ThePictureEndsInThePlainBase_AndAGrayCoverTakesTheDefault()
    {
        foreach (var dark in new[] { true, false })
        {
            var backdrop = AmbientBackdrop.Of(null, dark);
            var pixels = backdrop.Render(60, 80);
            var last = pixels[^(60 * 4)..];
            var plain = new[] { (byte)backdrop.Base.Packed, (byte)(backdrop.Base.Packed >> 8), (byte)(backdrop.Base.Packed >> 16), (byte)255 };
            Assert.That(last.Chunk(4), Is.All.EqualTo(plain), "no seam under the colored part");
            Assert.That(pixels[..4], Is.Not.EqualTo(plain), "the top is never flat");
            var gray = new Swatch(Rgb.FromBytes(120, 121, 122), 1);
            Assert.That(AmbientBackdrop.Of(new(gray, gray, gray), dark), Is.EqualTo(backdrop));
        }
    }

    [Test]
    public void ADarkCoverGivesItsWeakColor_NotTheSpeckOnIt()
    {
        // A dark red picture with a golden detail: no vibrant or muted candidate, and the most common color is almost black.
        var red = Rgb.FromBytes(62, 24, 32);
        var palette = new ArtworkPalette(Dominant: new(Rgb.FromBytes(16, 14, 15), .6))
        {
            Swatches = [new(Rgb.FromBytes(16, 14, 15), .6), new(red, .3), new(Rgb.FromBytes(212, 160, 60), .01)],
        };
        var first = AmbientBackdrop.Of(palette, true).First.ToLab().Polar;
        Assert.That(first.H, Is.EqualTo(red.ToLab().Polar.H).Within(.15));
        Assert.That(first.C, Is.GreaterThan(.03));
    }

    [AvaloniaTest]
    public void TheLatestColorsWin_AndAViewThatComesLaterShowsThem()
    {
        var dark = true;
        var enabled = true;
        var colors = new AmbientColors(page => AmbientBackdrop.Of(enabled ? page : null, dark));
        var first = new AmbientBackground(colors);
        var window = new Window { Width = 300, Height = 600, Content = new Grid { Children = { first } } };
        window.Show();
        try
        {
            colors.Refresh(false);
            Assert.That(first.Picture, Is.Null, "the first picture is drawn aside");
            ShellHarness.RunUntil(() => first.Picture is not null);

            var shown = new List<AmbientBackdrop>();
            colors.Changed += _ => shown.Add(colors.Backdrop!);
            var red = Palette(new(.6, .2, .5), new(.6, .2, 2));
            colors.SetPage(red);
            colors.SetPage(Palette(new(.6, .2, 3), new(.6, .2, 5)));
            colors.SetPage(red);
            ShellHarness.RunUntil(() => shown.Count > 0);
            ShellHarness.Wait(TimeSpan.FromMilliseconds(200));
            Assert.That(shown, Is.EqualTo(new[] { AmbientBackdrop.Of(red, true) }));

            // The theme changes at once, without a frame of the old colors.
            dark = false;
            colors.Refresh(false);
            Assert.That(shown, Has.Count.EqualTo(2));

            enabled = false;
            colors.Refresh(false);
            Assert.That(shown[^1], Is.EqualTo(AmbientBackdrop.Of(null, false)), "«Цвет из обложки» off");

            var header = new AmbientBackground(colors, first);
            ((Grid)window.Content!).Children.Add(header);
            window.UpdateLayout();
            Assert.That(header.Picture, Is.Not.Null);
            Assert.That(header.Bounds.Size, Is.EqualTo(new Size(300, 600)), "it fills its place");
            Assert.That(header.DesiredSize, Is.EqualTo(default(Size)), "and asks for none");
        }
        finally
        {
            window.Close();
        }
    }
}
