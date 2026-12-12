using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Localization;

/// <summary>
/// Home, «Сейчас играет» and the queue in both interface languages at 200 % font.
/// </summary>
public sealed class ShellLanguageTests
{
    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public async Task HomeNowPlayingAndQueueSpeakTheInterfaceLanguage(string language)
    {
        using var _ = TestLanguage.Use(language);
        var culture = language == "ru" ? TestLanguage.Russian : TestLanguage.English;
        await using var shell = ShellHarness.Create(fontScale: 2);

        // Home: the tab bar and the home sections.
        var home = shell.Get<Button>("TabButton.Home");
        Assert.That(AutomationProperties.GetName(home), Does.StartWith(Text("Shell.Home", culture) + ", " + Text("Shell.TabRole", culture)));
        shell.HomeSource.Snapshot = new(10, [], [FakeHomeSource.Album(1, "OK Computer")], 0);
        await shell.Home.RefreshAsync();
        shell.Pump();
        var recent = shell.Get<Control>("RecentShelf");
        Assert.That(Texts(recent), Does.Contain(Text("Shell.RecentlyAdded", culture)));
        var card = recent.GetVisualDescendants().OfType<AlbumCard>().Single();
        Assert.That(AutomationProperties.GetName(card), Does.StartWith(string.Format(Text("Home.AlbumCard", culture), "OK Computer", "Исполнитель")));

        // «Сейчас играет»: the transport and the line of the source.
        shell.StartAlbum();
        shell.OpenNowPlaying();
        Assert.That(AutomationProperties.GetName(shell.Get<Button>("NextButton")), Is.EqualTo(Text("Shell.Next", culture)));
        Assert.That(AutomationProperties.GetName(shell.Get<Button>("CollapseButton")), Is.EqualTo(Text("Shell.Collapse", culture)));
        var playingFrom = Text("Shell.PlayingFromAlbum", culture);
        Assert.That(Texts(shell.Window).Any(t => t.StartsWith(playingFrom[..playingFrom.IndexOf('{')], StringComparison.Ordinal)), Is.True);

        // The queue: the heading of «Далее» and the subheading of the source.
        shell.Click("QueueButton");
        ShellHarness.Wait(TimeSpan.FromMilliseconds(320));
        shell.Pump();
        Assert.That(Texts(shell.Window), Does.Contain(Text("Shell.Upcoming", culture)));
        var fromAlbum = Text("Shell.FromAlbum", culture);
        Assert.That(shell.Get<TextBlock>("SourceSubheading").Text, Does.StartWith(fromAlbum[..fromAlbum.IndexOf('{')]));
    }

    [Test]
    public void EnglishTextsAreNotTheRussianOnes()
    {
        foreach (var key in new[] { "Shell.Home", "Shell.RecentlyAdded", "Home.AlbumCard", "Shell.Next", "Shell.Collapse", "Shell.Upcoming", "Shell.FromAlbum" })
            Assert.That(Text(key, TestLanguage.English), Is.Not.EqualTo(Text(key, TestLanguage.Russian)), key);
    }

    private static string Text(string key, CultureInfo culture) =>
        Strings.ResourceManager.GetString(key, culture) ?? throw new AssertionException($"No {key} for {culture}.");

    private static List<string> Texts(Avalonia.Visual root) => root.GetVisualDescendants().OfType<TextBlock>()
        .Where(t => t.IsEffectivelyVisible && t.Text is not null).Select(t => t.Text!).ToList();
}
