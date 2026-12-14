using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Recommendations.Stats;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Podcasts;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Stats;
using PocketMusic.Tests.Podcasts;
using PocketMusic.Tests.Settings;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Localization;

/// <summary>
/// Settings, statistics and podcasts in English and Russian at a font scale of 200 %.
/// </summary>
public sealed class SettingsLanguageTests
{
    private static CultureInfo Culture(string language) => language == "ru" ? TestLanguage.Russian : TestLanguage.English;

    private static string Text(string key, string language)
    {
        var text = Strings.ResourceManager.GetString(key, Culture(language))!;
        if (language == "en")
            Assert.That(text, Is.Not.EqualTo(Strings.ResourceManager.GetString(key, TestLanguage.Russian)), key);
        return text;
    }

    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public void SettingsPageShowsTheSourceRowsInTheLanguage(string language)
    {
        using var _ = TestLanguage.Use(language);
        using var fixture = new SettingsViewFixture();
        var page = new SourcesSettingsView(fixture.Model);
        var root = new SettingsView(fixture.Model);
        var window = DesignTestApp.Show(new StackPanel { Children = { page, root } }, font: new DesignControlTests.Font(2));
        try
        {
            window.UpdateLayout();
            var rows = page.GetVisualDescendants().OfType<SettingsRow>().ToArray();
            var priority = rows.Single(r => r.Name == "AlbumSourcePriority");
            Assert.That(priority.Label, Is.EqualTo(Text("Settings.AlbumPriority", language)));
            Assert.That(priority.Value, Is.EqualTo(Text("Settings.AlbumPriorityOfficial", language)));
            Assert.That(root.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "SourcesWifiOnly").Description, Is.EqualTo(Text("Settings.WifiOnlyHint", language)));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public async Task StatisticsShowsTitlesSegmentsAndRowsInTheLanguage(string language)
    {
        using var _ = TestLanguage.Use(language);
        await using var shell = ShellHarness.Create(fontScale: 2);
        var report = new ListeningReport(45_600_000, 12400, 2, true, [new(2, "Земфира", 2)], [new(3, "Альбом", 1)], [new(4, "Первый", 2)]);
        StatisticsView.Register(shell.Navigator.Pages, () => new StatisticsViewModel(new Source(report), shell.Settings, shell.Navigator,
            shell.Shell, shell.Playback, shell.Library.Time, NullLogger<StatisticsViewModel>.Instance));
        var button = shell.Get<Button>("StatisticsButton");
        Assert.That(AutomationProperties.GetName(button), Is.EqualTo(Text("Stats.Title", language)));
        shell.Click(button);
        shell.View.FinishTransitions();
        ShellHarness.PumpUntil(() => Texts(shell).Contains(Text("Stats.Artists", language)));
        var texts = Texts(shell);
        Assert.That(texts, Does.Contain(Text("Stats.Title", language)));
        Assert.That(texts, Does.Contain(Text("Stats.Albums", language)));
        var chips = shell.Shell.SelectedTab.Stack.Top.View!.GetVisualDescendants().OfType<Chip>()
            .Where(c => c.IsEffectivelyVisible).Select(c => AutomationProperties.GetName(c)!).ToArray();
        Assert.That(chips, Has.Some.StartsWith(Text("Stats.Days30", language)));
        Assert.That(chips, Has.Some.StartsWith(Text("Stats.AllTime", language)));
    }

    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public async Task PodcastsPageShowsItsRowsInTheLanguage(string language)
    {
        using var _ = TestLanguage.Use(language);
        await using var rig = await PodcastRig.CreateAsync();
        using var scene = new PodcastScene(rig, new PodcastsRef(), large: true);
        var texts = scene.All<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToArray();
        Assert.That(texts, Does.Contain(Text("Podcasts.Title", language)));
        Assert.That(texts, Does.Contain(Text("Podcasts.EmptySubscriptions", language)));
        Assert.That(scene.Get<SettingsRow>("PodcastLink").Label, Is.EqualTo(Text("Podcasts.AddByLink", language)));
        Assert.That(scene.Get<SettingsRow>("PodcastSearch").Label, Is.EqualTo(Text("Podcasts.FindPodcast", language)));
        scene.View.Confirm([new Core.Podcasts.Subscription("Космос", new Uri("https://show.example/feed"))]);
        scene.Pump();
        var subscribe = Loc(language, "Podcasts.SubscribeTo", "Podcasts.Podcast.One");
        Assert.That(scene.All<TextBlock>().Select(t => t.Text), Does.Contain(subscribe));
    }

    private static string Loc(string language, string format, string word) =>
        string.Format(Culture(language), Text(format, language), "1 " + Text(word, language));

    private static string?[] Texts(ShellHarness shell) =>
        shell.Shell.SelectedTab.Stack.Top.View!.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToArray();

    private sealed class Source(ListeningReport report) : IStatistics
    {
        public Task<ListeningReport> ListeningAsync(ListeningPeriod period, CancellationToken token) => Task.FromResult(report);

        public Task<RecommendationReport> RecommendationsAsync(RecommendationPeriod period, CancellationToken token) =>
            Task.FromResult(new RecommendationReport(Enum.GetValues<RecommendationSurface>().Select(s => new SurfaceMetrics(s)).ToArray(), null, null));
    }
}
