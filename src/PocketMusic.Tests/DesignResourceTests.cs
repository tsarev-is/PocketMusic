using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using PocketMusic.DesignSystem.Controls;
using SkiaSharp;

namespace PocketMusic.Tests;

public sealed partial class DesignResourceTests
{
    [GeneratedRegex(@"песн|композици|артист|станци|\bволн[аеуы]|загрузи(ть|те|м|л)|вишлист|лайк|упс|!|^в очередь$|(?<!Теги и )MBID|MBID(?! скачанных треков, после импорта)|UIDT|FLOOD_WAIT", RegexOptions.IgnoreCase)]
    private static partial Regex ForbiddenCopy();

    private static IEnumerable<XAttribute> LayoutLiterals(XElement root)
    {
        string[] sizes = ["Margin", "Padding", "FontSize", "Width", "Height", "MinHeight", "MinWidth", "MaxWidth", "MaxHeight", "CornerRadius", "Spacing"];
        foreach (var attribute in root.DescendantsAndSelf().Attributes())
        {
            string value = attribute.Value.Trim();
            if (value.StartsWith('{')) continue;
            bool color = value.StartsWith('#') || (attribute.Name.LocalName is "Color" or "Background" or "Foreground" or "BorderBrush"
                && value != "Transparent");
            if (color || sizes.Contains(attribute.Name.LocalName) && value.Split(',', ' ').Any(x =>
                double.TryParse(x, System.Globalization.CultureInfo.InvariantCulture, out double n) && n != 0)) yield return attribute;
        }
    }

    [Test]
    public void ScreenLayoutUsesOnlyTokens()
    {
        Assert.That(LayoutLiterals(XElement.Parse("<Panel Margin='12' />")), Is.Not.Empty);
        Assert.That(LayoutLiterals(XElement.Parse("<Panel Margin='{StaticResource Space.M}' />")), Is.Empty);
        foreach (string file in Directory.GetFiles(RepositoryPaths.File("src", "PocketMusic", "Views"), "*.axaml", SearchOption.AllDirectories))
            Assert.That(LayoutLiterals(XElement.Load(file)), Is.Empty, file);
    }

    [TestCase("Теги и MBID скачанных треков, после импорта", false)]
    [TestCase("Теги и MBID", true)]
    [TestCase("MBID скачанных треков, после импорта", true)]
    public void OnlyTheRequiredPrivacyDisclosureCanUseTheTechnicalIdentifier(string text, bool forbidden) =>
        Assert.That(ForbiddenCopy().IsMatch(text), Is.EqualTo(forbidden));

    [Test]
    public void CopyUsesTheRussianGlossary()
    {
        Assert.That(ForbiddenCopy().IsMatch("Загрузить песню!"), Is.True);
        string root = RepositoryPaths.File("src", "PocketMusic");
        var strings = XDocument.Load(Path.Combine(root, "Resources", "Strings.resx")).Descendants("data").Select(x => x.Element("value")!.Value);
        var markup = Directory.GetFiles(root, "*.axaml", SearchOption.AllDirectories).SelectMany(path => XElement.Load(path)
            .DescendantsAndSelf().Attributes().Where(x => x.Name.LocalName is "Content" or "Text").Select(x => x.Value));
        Assert.That(strings.Concat(markup).Where(s => ForbiddenCopy().IsMatch(s)), Is.Empty);
    }

    [Test]
    public void BothDictionariesHaveIdenticalRoles()
    {
        var path = RepositoryPaths.File("src", "PocketMusic", "DesignSystem", "Themes");
        string[] Keys(string theme) => XElement.Load(Path.Combine(path, theme + ".axaml")).Elements()
            .Select(x => x.Attributes().Single(a => a.Name.LocalName == "Key").Value).ToArray();
        Assert.That(Keys("Light"), Is.EquivalentTo(Keys("Dark")));
    }

    [Test]
    public void BothBundledFontSubsetsContainEveryIcon()
    {
        var fields = typeof(Icons).GetFields(BindingFlags.Static | BindingFlags.Public);
        var listing = File.ReadAllLines(RepositoryPaths.File("build", "icons", "icons.txt"))
            .Select(x => Convert.ToInt32(x.Split(' ')[1], 16));
        var codes = fields.Select(f => (int)((string)f.GetRawConstantValue()!)[0]).ToArray();
        Assert.That(codes, Is.EquivalentTo(listing));
        foreach (var suffix in new[] { "Outlined", "Filled" })
        {
            using var face = SKTypeface.FromFile(RepositoryPaths.File("src", "PocketMusic", "Assets", "Icons", "MaterialSymbolsRounded-" + suffix + ".ttf"));
            Assert.That(codes.All(face.ContainsGlyph), Is.True);
        }
    }

    [Test, Category("AndroidBuild"), Explicit("Check the merged manifest produced by the Android build.")]
    public void BuiltAndroidManifestRequestsNoVibrationPermission()
    {
        var path = Environment.GetEnvironmentVariable("POCKETMUSIC_MERGED_MANIFEST");
        Assert.That(path, Is.Not.Null.And.Not.Empty, "Specify the merged manifest from this build.");
        var manifest = XElement.Load(path!);
        Assert.That((string?)manifest.Attribute("package"), Is.EqualTo("com.pocketmusic"));
        Assert.That(manifest.Descendants().Attributes().Select(a => a.Value), Does.Not.Contain("android.permission.VIBRATE"));
    }
}
