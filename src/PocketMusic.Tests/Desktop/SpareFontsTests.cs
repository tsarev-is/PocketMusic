using Avalonia.Headless.NUnit;
using Avalonia.Platform;
using PocketMusic.Desktop.Platform;
using SkiaSharp;

namespace PocketMusic.Tests.Desktop;

/// <summary>
/// The font that shows Chinese, Japanese and Korean signs on a system without one.
/// </summary>
public sealed class SpareFontsTests
{
    [Test]
    public void OnlyTheScriptsTheSystemDoesNotKnowGetTheFont()
    {
        Assert.That(SpareFonts.Missing(_ => true), Is.Empty);
        Assert.That(SpareFonts.Missing(sign => sign != '한').Single().UnicodeRange.IsInRange('글'), Is.True);
        var all = SpareFonts.Missing(_ => false);
        Assert.That("喝茶的酒鬼，あア한글「」".Where(sign => !all.Any(font => font.UnicodeRange.IsInRange(sign))), Is.Empty);
        Assert.That("Чайный пьяница Wine 1".Where(sign => all.Any(font => font.UnicodeRange.IsInRange(sign))), Is.Empty, "the usual text keeps its font");
    }

    [AvaloniaTest]
    public void TheFontHasTheSigns()
    {
        using var stream = AssetLoader.Open(new Uri(SpareFonts.Family.Split('#')[0]));
        using var face = SKTypeface.FromStream(stream);
        Assert.That(face.FamilyName, Is.EqualTo(SpareFonts.Family.Split('#')[1]));
        Assert.That("你喝茶酒鬼，あア한글".Where(sign => !face.ContainsGlyph(sign)), Is.Empty);
    }
}
