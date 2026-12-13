using System.Diagnostics;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Recommendations.Editions;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Editions;
using PocketMusic.Health;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Tests.Health;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Localization;

/// <summary>
/// «Здоровье библиотеки» and «Подборки» in English and in Russian at the font scale of 200 %.
/// </summary>
public sealed class HealthLanguageTests
{
    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public async Task LibraryHealthSpeaksTheLanguageOfTheInterface(string language)
    {
        using var _ = TestLanguage.Use(language);
        await using var shell = ShellHarness.Create(tracks: 0, fontScale: 2);
        var (_, file) = await shell.Library.TrackAsync("Song");
        await shell.Library.AnalysedAsync(file, state: "failed");
        var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        using var messages = new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout());
        HealthReportViewModel? report = null;
        shell.Navigator.Pages.Register<HealthReportRef>(_ => report = new HealthReportViewModel(new HealthQueries(shell.Library.Database),
            shell.Library.Events, new HealthSignals(), new Navigation(), messages, clock, NullLogger<HealthReportViewModel>.Instance, new NoWait()),
            model => new HealthReportView((HealthReportViewModel)model));
        shell.Navigator.Open(new HealthReportRef());
        shell.View.FinishTransitions();
        var elapsed = Stopwatch.StartNew();
        while (report?.Idle != true)
        {
            Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(10)), "the report settles");
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(1);
            clock.Advance(TimeSpan.FromMilliseconds(600));
        }

        shell.Pump();
        var texts = Texts(shell);
        Assert.Multiple(() =>
        {
            Assert.That(texts, Does.Contain(Text("Health.Title", language)));
            Assert.That(texts, Does.Contain(Text("Health.Name.Broken", language)).And.Contain(Text("Health.Hint.Broken", language)));
            Assert.That(texts, Does.Contain(Text("Health.Name.NoTags", language)).And.Contain(Text("Health.Ok", language)));
        });
        if (language == "en")
        {
            foreach (var key in new[] { "Health.Title", "Health.Name.Broken", "Health.Hint.Broken", "Health.Ok" })
                Assert.That(Text(key, "en"), Is.Not.EqualTo(Text(key, "ru")), key);
        }
    }

    [AvaloniaTest]
    [TestCase("en")]
    [TestCase("ru")]
    public async Task MixesSpeakTheLanguageOfTheInterface(string language)
    {
        using var _ = TestLanguage.Use(language);
        await using var shell = ShellHarness.Create(tracks: 0, fontScale: 2);
        var store = new EditionStore(shell.Library.Writer, shell.Library.Time);
        shell.Navigator.Pages.Register<EditionsRef>(target => target,
            _ => new EditionsView(store, shell.Navigator, shell.Library.Time, NullLogger<EditionsView>.Instance));
        shell.Navigator.Open(new EditionsRef());
        shell.View.FinishTransitions();
        ShellHarness.PumpUntil(() => shell.View.GetVisualDescendants().OfType<SettingsRow>().Any(row => row.Name == "Edition.mix.0"));
        shell.Pump();
        var mixes = shell.View.GetVisualDescendants().OfType<SettingsRow>().Single(row => row.Name == "Edition.mix.0");
        var texts = Texts(shell);
        Assert.Multiple(() =>
        {
            Assert.That(texts, Does.Contain(Text("Editions.Title", language)));
            Assert.That(texts, Does.Contain(Text("Editions.Mixes", language)));
            Assert.That(mixes.Description, language == "en" ? Does.Not.Match("[А-Яа-яЁё]") : Does.Match("[А-Яа-яЁё]"));
        });
        if (language == "en")
        {
            foreach (var key in new[] { "Editions.Title", "Editions.Mixes", "Editions.Hint.SmallCollectionText" })
                Assert.That(Text(key, "en"), Is.Not.EqualTo(Text(key, "ru")), key);
        }
    }

    private static string Text(string key, string language) =>
        Strings.ResourceManager.GetString(key, language == "ru" ? TestLanguage.Russian : TestLanguage.English)!;

    private static List<string> Texts(ShellHarness shell)
    {
        var visible = shell.View.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible).ToList();
        return visible.OfType<TextBlock>().Select(text => text.Text ?? "")
            .Concat(visible.Select(control => AutomationProperties.GetName(control) ?? "")).Where(text => text.Length > 0).ToList();
    }

    private sealed class NoWait : IAnalysisWait
    {
        public string? Reason => null;

        public event Action? Changed
        {
            add
            {
            }

            remove
            {
            }
        }
    }

    private sealed class Navigation : IHealthNavigation
    {
        public void Open(NavRef target)
        {
        }

        public void FindCopy(string query)
        {
        }

        public void FindBetterCopy(long trackId)
        {
        }

        public void Listen(long trackId)
        {
        }

        public void AddFiles()
        {
        }

        public void OpenServices()
        {
        }

        public void OpenTrackDetails(long trackId)
        {
        }

        public Task<byte[]?> PickImageAsync() => Task.FromResult<byte[]?>(null);
    }
}
