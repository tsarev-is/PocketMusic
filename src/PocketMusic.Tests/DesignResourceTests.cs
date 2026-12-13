using PocketMusic.Core.Text;
using Avalonia.Controls.Primitives;
using Avalonia.Automation;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using PocketMusic.Core.Presentation.Color;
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

    /// <summary>
    /// Keys whose Russian text was a code literal before the texts moved to resources and kept its wording: internet radio names
    /// its «станции» (the glossary row is about the personal radio), the transfer and the history import quote the services'
    /// own names («Сохранённые песни», «Загрузить данные»), and the rest are left for the owner's review.
    /// </summary>
    private static readonly string[] GlossaryExceptions =
    [
        "Radio.", "Transfer.SavedSongs", "Transfer.FollowDisclosure", "HistoryImport.HowTo", "Discography.Edition",
        "Health.Hint.NoLyrics", "Shell.LoadCredits",
    ];

    [Test]
    public void CopyUsesTheRussianGlossary()
    {
        Assert.That(ForbiddenCopy().IsMatch("Загрузить песню!"), Is.True);
        string root = RepositoryPaths.File("src", "PocketMusic");
        var strings = XDocument.Load(Path.Combine(root, "Resources", "Strings.ru.resx")).Descendants("data")
            .Where(x => !GlossaryExceptions.Any(prefix => x.Attribute("name")!.Value.StartsWith(prefix, StringComparison.Ordinal)))
            .Select(x => x.Element("value")!.Value);
        var markup = Directory.GetFiles(root, "*.axaml", SearchOption.AllDirectories).SelectMany(path => XElement.Load(path)
            .DescendantsAndSelf().Attributes().Where(x => x.Name.LocalName is "Content" or "Text").Select(x => x.Value));
        Assert.That(strings.Concat(markup).Where(s => ForbiddenCopy().IsMatch(s)), Is.Empty);
    }

    [Test]
    public void ScreensDoNotDeclarePressTemplatesOrLocalFlatStyles()
    {
        var root = RepositoryPaths.File("src", "PocketMusic");
        var screens = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(file => Path.GetExtension(file) is ".cs" or ".axaml")
            .Where(file => Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar)[0] is not ("DesignSystem" or "obj" or "bin"));
        foreach (var screen in screens)
        {
            var code = File.ReadAllText(screen);
            var expectedFlatUses = Path.GetRelativePath(root, screen).Replace(Path.DirectorySeparatorChar, '/') switch
            {
                "Player/NowPlayingView.cs" => 4, // Playback controls and metadata actions.
                "Shell/ShellView.cs" => 1, // Bottom navigation.
                _ => 0,
            };
            var declaredClasses = Path.GetExtension(screen) == ".axaml"
                ? XElement.Parse(code).DescendantsAndSelf().Attributes("Classes")
                    .SelectMany(a => a.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                : Regex.Matches(Regex.Replace(code, @"(?m)^\s*//.*$", ""), @"""(flat|row)""").Select(match => match.Groups[1].Value);
            Assert.Multiple(() =>
            {
                Assert.That(code, Does.Not.Contain("ItemFeedback"), screen);
                Assert.That(code, Does.Not.Contain("PillFace"), screen);
                Assert.That(code, Does.Not.Contain(":action-pressed"), screen);
                Assert.That(declaredClasses.Count(name => name == "flat"), Is.EqualTo(expectedFlatUses), screen);
                Assert.That(declaredClasses, Does.Not.Contain("row"), screen);
            });
        }
    }

    internal static void AssertSharedRows(Control screen)
    {
        var buttons = screen.GetVisualDescendants().OfType<Button>()
            .Where(button => button.IsEffectivelyVisible && button.IsEffectivelyEnabled);
        var localRows = buttons.Where(button => button is not (ItemSurface or CheckBox) &&
            (button.Classes.Contains("row") ||
             button.Classes.Contains("flat") && button.HorizontalAlignment == HorizontalAlignment.Stretch &&
             button.Bounds.Height >= 56 && double.IsNaN(button.Width) && button.Parent is not Grid { Name: "TabButtons" }));
        Assert.That(localRows.Select(button => button.Name ?? AutomationName(button)), Is.Empty, screen.Name ?? screen.GetType().Name);

        static string AutomationName(Button button) =>
            Avalonia.Automation.AutomationProperties.GetName(button) ?? button.Content?.ToString() ?? button.GetType().Name;
    }

    [AvaloniaTest]
    public void FluentScrollBarNamesFollowTheActiveLanguage()
    {
        var vertical = new ScrollBar { Orientation = Orientation.Vertical, Minimum = 0, Maximum = 100, ViewportSize = 10, Height = 200 };
        var horizontal = new ScrollBar { Orientation = Orientation.Horizontal, Minimum = 0, Maximum = 100, ViewportSize = 10 };
        var window = DesignTestApp.Show(new StackPanel { Children = { vertical, horizontal } });
        var previous = UiLanguage.Of(System.Globalization.CultureInfo.CurrentUICulture.Name) ?? UiLanguage.Russian;
        try
        {
            string?[] Names(ScrollBar bar) => bar.GetVisualDescendants().OfType<Control>()
                .Where(part => part.IsEffectivelyVisible && part is Thumb or RepeatButton)
                .Select(AutomationProperties.GetName).ToArray();
            UiLanguage.Apply(UiLanguage.English);
            Assert.That(Names(vertical), Is.EquivalentTo(new[] { "Line up", "Page up", "Position", "Page down", "Line down" }));
            UiLanguage.Apply(UiLanguage.Russian);
            Assert.That(Names(vertical), Is.EquivalentTo(new[] { "На строку вверх", "На страницу вверх", "Положение прокрутки", "На страницу вниз", "На строку вниз" }));
            Assert.That(Names(horizontal), Is.EquivalentTo(new[] { "На столбец влево", "На страницу влево", "Положение прокрутки", "На страницу вправо", "На столбец вправо" }));
        }
        finally
        {
            window.Close();
            UiLanguage.Apply(previous);
        }
    }

    [AvaloniaTest]
    public void SharedComponentsResolveTheirDesignTokens()
    {
        var card = new AlbumCard("Альбом", "Исполнитель", DateTimeOffset.MinValue, TimeProvider.System);
        var track = new TrackRow();
        var action = Ui.Row("Открыть", () => { });
        var chip = new Chip("Треки");
        var screenChip = new Chip("Треки");
        var screenButton = Ui.Button("Продолжить", () => { }, "secondary");
        var sheet = new BottomSheet(Ui.Text("Выбрать"), new StackPanel { Children = { card, track, chip, action } });
        var window = DesignTestApp.Show(new StackPanel { Children = { screenChip, screenButton, sheet } }, ThemeVariant.Light);
        try
        {
            var face = card.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "ItemBackground");
            var feedback = card.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "ItemFeedback");
            Assert.Multiple(() =>
            {
                Assert.That(sheet.CornerRadius, Is.EqualTo(window.FindResource("Radius.Sheet")));
                Assert.That(sheet.Background, Is.EqualTo(window.FindResource(ThemeVariant.Light, "Surface2")));
                Assert.That(card.CornerRadius, Is.EqualTo(window.FindResource("Radius.Card")));
                Assert.That(face.Background, Is.EqualTo(window.FindResource(ThemeVariant.Light, "Surface.Card")));
                Assert.That(track.MinHeight, Is.EqualTo(window.FindResource("Size.TrackRow")));
                Assert.That(action.MinWidth, Is.EqualTo(window.FindResource("Size.Touch")));
                Assert.That(chip.CornerRadius, Is.EqualTo(window.FindResource("Radius.Chip")));
                Assert.That(chip.Background, Is.SameAs(window.FindResource(ThemeVariant.Light, "Surface.OnSheet")));
                Assert.That(screenChip.Background, Is.SameAs(sheet.Background));
                Assert.That(screenButton.Background, Is.SameAs(sheet.Background));
                Assert.That(feedback.Transitions!.OfType<Avalonia.Animation.DoubleTransition>().Single().Duration,
                    Is.EqualTo(window.FindResource("Motion.Press")));
            });
            AssertSharedRows(sheet);
        }
        finally { window.Close(); }
    }

    [Test]
    public void BothDictionariesHaveIdenticalRoles()
    {
        var path = RepositoryPaths.File("src", "PocketMusic", "DesignSystem", "Themes");
        string[] Keys(string theme) => XElement.Load(Path.Combine(path, theme + ".axaml")).Elements()
            .Select(x => x.Attributes().Single(a => a.Name.LocalName == "Key").Value).ToArray();
        Assert.That(Keys("Light"), Is.EquivalentTo(Keys("Dark")));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void OnSheetFillContrastsWithTheSheetAndTheLabel(bool dark)
    {
        var theme = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        var window = DesignTestApp.Show(new Border(), theme);
        try
        {
            Rgb Read(string key)
            {
                var color = ((ISolidColorBrush)window.FindResource(theme, key)!).Color;
                return Rgb.FromBytes(color.R, color.G, color.B);
            }

            var fill = Read("Surface.OnSheet");
            var pressed = Read("Surface.OnSheet.Pressed");
            var sheet = Read("Surface2");
            var label = Read("Text.Primary");
            Assert.That(pressed, Is.Not.EqualTo(fill));
            Assert.That(Read("ChipAndSecondaryPressedBackground"), Is.EqualTo(Read("Surface3")));
            foreach (var color in new[] { fill, pressed })
            {
                Assert.That(color.Contrast(sheet), Is.GreaterThanOrEqualTo(3));
                Assert.That(color.Contrast(label), Is.GreaterThanOrEqualTo(4.5));
            }
        }
        finally { window.Close(); }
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
