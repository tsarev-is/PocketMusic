using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.SmartPlaylists;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Library;
using PocketMusic.Resources;
using PocketMusic.Search;
using PocketMusic.Tests.LibraryUi;
using PocketMusic.Tests.Search;
using PocketMusic.Tests.Shell;
using static PocketMusic.Tests.LibraryUi.LibraryScreenTests;

namespace PocketMusic.Tests.Localization;

/// <summary>
/// The library, the smart playlist editor and the search in English and in Russian at double font size.
/// </summary>
public sealed class LibraryLanguageTests
{
    private readonly LibraryScreenTests harness = new();

    [TearDown]
    public void TearDown() => harness.DisposeServices();

    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public async Task LibraryAndSmartPlaylistEditorSpeakTheInterfaceLanguage(string language)
    {
        using var _ = TestLanguage.Use(language);
        await using var h = harness.Start(scale: 2, height: 1100);
        var actions = Screen(h).Model.Actions;
        await actions.Smart.SaveAsync("Smart 1", new("all", [new("favorite", "is_false")], new()));
        h.Click(Button(Screen(h), LibraryLabels.Section(Section.Playlists)));

        var smart = Text("Library.SmartSubtitle", language).Replace("{0}", "");
        ShellHarness.RunUntil(() => Find<TextBlock>(Screen(h), t => t.Text?.StartsWith(smart, StringComparison.Ordinal) == true) != null);
        var sheets = h.View.Sheets;
        h.Tap(Button(Screen(h), Text("LibCreate", language)));
        Assert.That(Button(sheets, Text("Player.Folder", language)), Is.Not.Null);
        h.Tap(Button(sheets, Text("Library.SmartPlaylist", language)));
        ShellHarness.RunUntil(() => Find<TextBlock>(sheets, t => t.Text == Text("Library.SmartTemplates", language)) != null);
        Assert.Multiple(() =>
        {
            Assert.That(Find<TextBlock>(sheets, t => t.Text == Text("Library.SmartTemplates", language)), Is.Not.Null);
            Assert.That(Button(sheets, Text("Library.SmartTemplateForgottenLiked", language)).IsEnabled, Is.True);
            Assert.That(Button(sheets, Text("Library.SmartAddRule", language)).IsEnabled, Is.True);
        });
        Distinct(language, "Library.SmartSubtitle", "LibCreate", "Player.Folder", "Library.SmartPlaylist", "Library.SmartTemplates",
            "Library.SmartTemplateForgottenLiked", "Library.SmartAddRule");
    }

    [AvaloniaTest]
    [TestCase("en", "5 tracks", "21 tracks")]
    [TestCase("ru", "5 треков", "21 трек")]
    public async Task PlaylistRowsCountTheirTracksInTheInterfaceLanguage(string language, string five, string twentyOne)
    {
        // English counts with one and other (21 tracks), Russian with one, few and many (21 трек).
        using var _ = TestLanguage.Use(language);
        await using var h = harness.Start();
        var actions = Screen(h).Model.Actions;
        await actions.Playlists.CreateAsync("Five", [.. Enumerable.Range(1, 5).Select(i => (long)i)]);
        await actions.Playlists.CreateAsync("Twenty-one", [.. Enumerable.Range(1, 21).Select(i => (long)i)]);
        h.Click(Button(Screen(h), LibraryLabels.Section(Section.Playlists)));

        ShellHarness.RunUntil(() => Find<TextBlock>(Screen(h), t => t.Text == twentyOne) != null);
        Assert.That(Find<TextBlock>(Screen(h), t => t.Text == five), Is.Not.Null);
    }

    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public async Task SearchSpeaksTheInterfaceLanguage(string language)
    {
        using var _ = TestLanguage.Use(language);
        var rig = SearchRig.Start(scale: 2);
        await using var shell = rig.Harness;
        using var model = rig.Model;
        Await(rig, () => HasText(rig, Text("Search.Genres", language)));
        // At double font size a narrow field may show the short hint; either is in the interface language.
        Assert.That(rig.View.Field.Box.PlaceholderText, Is.EqualTo(Text("Search.Placeholder", language)).Or.EqualTo(Text("Search.ShortPlaceholder", language)));

        rig.View.Field.Box.Text = "qwzx";
        rig.Harness.Pump();
        Await(rig, () => rig.Model.State == SearchScreenState.NothingFound);
        Await(rig, () => HasText(rig, string.Format(Text("Search.NothingFound", language), "qwzx")));
        Assert.Multiple(() =>
        {
            Assert.That(HasText(rig, Text("Search.NothingFoundHint", language)), Is.True);
            Assert.That(rig.View.GetVisualDescendants().OfType<Button>().Any(b => b.IsEffectivelyVisible &&
                (AutomationProperties.GetName(b) == Text("Search.ClearQuery", language) || b.Content as string == Text("Search.ClearQuery", language))), Is.True);
        });
        Distinct(language, "Search.Genres", "Search.Placeholder", "Search.NothingFound", "Search.NothingFoundHint", "Search.ClearQuery");
    }

    private static string Text(string key, string language) =>
        Strings.ResourceManager.GetString(key, language == "ru" ? TestLanguage.Russian : TestLanguage.English)
        ?? throw new AssertionException($"No resource {key}");

    private static void Distinct(string language, params string[] keys)
    {
        if (language != "en")
            return;
        foreach (var key in keys)
            Assert.That(Text(key, "en"), Is.Not.EqualTo(Text(key, "ru")), key);
    }

    private static bool HasText(SearchRig rig, string text) =>
        rig.View.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == text);

    private static void Await(SearchRig rig, Func<bool> condition)
    {
        ShellHarness.PumpUntil(condition);
        rig.Harness.Pump();
        Assert.That(condition(), Is.True);
    }
}
