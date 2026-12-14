using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.DesignSystem;
using PocketMusic.Core.Settings;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Recommendations;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Metadata;
using PocketMusic.Tests.Podcasts;
using PocketMusic.Tests.Recommendations;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;
using static PocketMusic.Tests.Settings.SettingsViewTests;

namespace PocketMusic.Tests.Settings;

public sealed class SettingsPagesTests
{
    [AvaloniaTest]
    public async Task EachPageIsOnTheSameStackAndRestoresItsScroll()
    {
        await using var shell = ShellHarness.Create(height: 440, fontScale: 2, access: false, recommendations: true, equalizer: true);
        using var car = new CarHost();
        await using var metadata = await MetadataRig.CreateAsync(withSources: true);
        await using var podcasts = await PodcastRig.CreateAsync();
        await using var taste = await TasteRig.CreateAsync();
        var recommendations = new RecommendationSettingsViewModel(shell.Recommendations!, new TasteReset(taste.Affinities, taste.Graph), shell.Navigator, shell.Snackbars);
        using var fixture = new SettingsViewFixture(shell.Navigator, shell.Library.Storage,
            recommendations: recommendations, equalizer: shell.Equalizer, carMode: car.Mode,
            covers: metadata.CoverPolicy, podcasts: podcasts.Downloads);
        using var services = Register(shell, fixture, new RecordingLibraryCommands());
        shell.Click("SettingsButton");
        var root = shell.Shell.SelectedTab.Stack.Top.View!;

        foreach (var (route, view, expectedRows) in new (NavRef, Type, string[])[]
        {
            (new SettingsStorageRef(), typeof(StorageSettingsView),
                [Strings.SettingsTrash, Strings.SettingsCache, NetworkTrackTexts.Cache, Strings.Podcasts_Downloads, Strings.Podcasts_DeletePlayed, Strings.Podcasts_DeleteDownloads,
                    Strings.CoverStorageTitle, Strings.AnalysisCharging, Strings.SettingsCollectionFolder, Strings.ScopedAccessTitle]),
            (new SettingsPlaybackRef(), typeof(SoundSettingsView),
                [Strings.Equalizer_Title, Strings.SettingsLoudness, Strings.SettingsPreamp, Strings.Crossfade_Title, Strings.Crossfade_Smooth, Strings.Crossfade_SoftFades]),
            (new SettingsSourcesRef(), typeof(SourcesSettingsView), ["YouTube", "SoundCloud", "Bandcamp", "Soulseek", Strings.Settings_AlbumPriority, Strings.ExtractorTitle]),
            (new SettingsRecommendationsRef(), typeof(RecommendationsSettingsView),
                [RecommendationTexts.NoveltyTitle, RecommendationTexts.Versions, RecommendationTexts.Languages,
                    RecommendationTexts.Years, RecommendationTexts.Voice, RecommendationTexts.NeverPlay,
                    RecommendationTexts.Reset, NetworkTrackTexts.Title]),
            (new SettingsBackupsRef(), typeof(BackupSettingsView),
                [Strings.SettingsOpenBackup, Strings.SettingsPrivateStatus, Strings.SettingsRunBackup, Strings.SettingsBackupToggle, Strings.SettingsRestore, Strings.SettingsBackupFolder]),
            (new SettingsMoreRef(), typeof(MoreSettingsView),
                [Strings.SettingsFindMusic, HistoryImportTexts.SettingsEntry, HealthTexts.Title, UpgradeTexts.Title,
                    Strings.SettingsHidden, CarModeTexts.Title, BackgroundTexts.Title, Strings.SettingsAbout]),
            (new SettingsCarRef(), typeof(CarSettingsView), [CarModeTexts.Automatic, CarModeTexts.Start]),
            (new SettingsAboutRef(), typeof(AboutSettingsView),
                [Strings.SettingsVersion, Strings.PrivacyServicesTitle, Strings.PrivacyLogTitle, Strings.SettingsLicenses, DiagnosticsTexts.Title]),
        })
        {
            var rootScroll = root.GetVisualDescendants().OfType<ScrollViewer>().First();
            rootScroll.Offset = new Vector(0, 100);
            shell.Pump();
            var before = rootScroll.Offset.Y;
            Assert.That(before, Is.Positive);
            Assert.That(shell.Navigator.Open(route), Is.True, route.ToString());
            shell.View.FinishTransitions();
            shell.Pump();
            var page = shell.Shell.SelectedTab.Stack.Top;
            Assert.That(page.AvailableWithoutCollection, Is.True);
            Assert.That(page.View, Is.TypeOf(view));
            Assert.That(Visible<SettingsRow>(page.View!).Select(row => row.Label), Is.SupersetOf(expectedRows));
            var scroll = page.View!.GetVisualDescendants().OfType<ScrollViewer>().First();
            scroll.Offset = new Vector(0, 70);
            shell.Pump();
            var pageOffset = scroll.Offset.Y;
            Assert.That(shell.Navigator.Open(new SettingsLicensesRef()), Is.True);
            Assert.That(shell.View.HandleBack(), Is.True);
            shell.View.FinishTransitions();
            shell.Pump();
            Assert.That(shell.Shell.SelectedTab.Stack.Top, Is.SameAs(page));
            Assert.That(scroll.Offset.Y, Is.EqualTo(pageOffset).Within(1), route.ToString());

            Assert.That(shell.View.HandleBack(), Is.True);
            shell.View.FinishTransitions();
            shell.Pump();
            Assert.That(shell.Shell.SelectedTab.Stack.Top.View, Is.SameAs(root));
            Assert.That(rootScroll.Offset.Y, Is.EqualTo(before).Within(1), route.ToString());
        }

        Assert.That(Row(root, Strings.Settings_Sound).Icon, Is.EqualTo(Icons.GraphicEq));
        Assert.That(Row(root, RecommendationTexts.Title).Description,
            Is.EqualTo(RecommendationTexts.Novelty(recommendations.Novelty)));
        await recommendations.Actions.Settings.SetAsync(RecommendationSettings.Novelty, 60);
        shell.Pump();
        Assert.That(Row(root, RecommendationTexts.Title).Description, Is.EqualTo(RecommendationTexts.Novelty(60)));
        Open<MoreSettingsView>(shell, Strings.Settings_More);
        var carPage = Open<CarSettingsView>(shell, CarModeTexts.Title);
        Assert.That(Row(carPage, CarModeTexts.Automatic), Is.Not.Null);
    }

    [AvaloniaTest]
    [TestCase(100, true, true)]
    [TestCase(0, true, false)]
    [TestCase(49, true, false)]
    [TestCase(100, false, false)]
    public void StorageCardsOnlyShowAConsistentBar(long total, bool access, bool showsBar)
    {
        using var fixture = new SettingsViewFixture();
        fixture.Access.HasCollectionAccess = access;
        fixture.Usage.Loading = new();
        fixture.Usage.Loading.SetResult(new StorageUsage(access, 20, 2, 30, 0, 0, 0) { TotalBytes = total });
        var root = new SettingsView(fixture.Model);
        var storage = new StorageSettingsView(fixture.Model);
        var window = DesignTestApp.Show(root);
        try
        {
            foreach (var page in new SettingsPageView[] { root, storage })
            {
                window.Content = page;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();
                var summary = page.GetVisualDescendants().OfType<StorageSummary>().Single();
                var bar = summary.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "StorageBar");
                Assert.That(bar.IsEffectivelyVisible, Is.EqualTo(showsBar));
                var texts = VisibleText(summary).Select(text => text.Text).ToArray();
                if (access)
                {
                    Assert.That(texts, Has.Some.StartsWith(SettingsText.Size(20)));
                    Assert.That(texts, Does.Contain(string.Format(Strings.Settings_FreeSpace, SettingsText.Size(30))));
                }
                else
                {
                    Assert.That(texts, Does.Contain(Strings.SettingsNoAccess));
                    Assert.That(texts, Has.None.StartsWith(SettingsText.Size(0)));
                }
                if (!showsBar) continue;
                var columns = ((Grid)bar.Child!).ColumnDefinitions;
                Assert.That(columns.Select(column => column.Width.Value), Is.EqualTo(new[] { 20d, 50d, 30d }));
                Assert.That(columns.Select(column => column.ActualWidth / bar.Bounds.Width),
                    Is.EqualTo(new[] { .2, .5, .3 }).Within(.01));
            }
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void RootShowsTheFailureEvenWhenTheOtherCopySucceeded()
    {
        using var fixture = new SettingsViewFixture();
        var now = fixture.Clock.GetUtcNow();
        fixture.Backup.Status =
            [new(SnapshotPart.Open, now, now, null), new(SnapshotPart.Private, now.AddDays(-1), now, BackupCodes.NoSpace)];
        var root = new SettingsView(fixture.Model);
        var window = DesignTestApp.Show(root);
        try
        {
            var row = Row(root, Strings.SettingsBackups);
            Assert.That(row.Description, Is.EqualTo($"{Strings.SettingsPrivateStatus} · {Strings.SettingsNoSpace}"));
            fixture.Backup.Status[1] = fixture.Backup.Status[1] with { ErrorCode = null };
            fixture.Backup.RaiseStatusChanged();
            Assert.That(row.Description, Is.EqualTo(string.Format(Strings.SettingsBackupLast, SettingsText.BackupDate(now, fixture.Clock))));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void OverlappingPagesShareSubscriptionsAndReleaseOnlyTheirOwnParts()
    {
        using var fixture = new SettingsViewFixture();
        var root = new SettingsView(fixture.Model);
        var storage = new StorageSettingsView(fixture.Model);
        var panels = new Grid { Children = { root, storage } };
        var window = DesignTestApp.Show(panels);
        try
        {
            Assert.That((fixture.Usage.UsageReads, fixture.Usage.CacheReads, fixture.Backup.StateReads), Is.EqualTo((1, 1, 1)));
            fixture.Access.RaiseChanged();
            Assert.That(fixture.Usage.UsageReads, Is.EqualTo(2), "only one access subscription for the two pages");

            panels.Children.Remove(root);
            fixture.Backup.RaiseStatusChanged();
            Assert.That(fixture.Backup.StateReads, Is.EqualTo(1));
            fixture.Access.RaiseChanged();
            Assert.That(fixture.Usage.UsageReads, Is.EqualTo(3));

            panels.Children.Add(root);
            Assert.That((fixture.Usage.UsageReads, fixture.Backup.StateReads), Is.EqualTo((3, 2)));
            panels.Children.Remove(storage);
            fixture.Backup.RaiseStatusChanged();
            fixture.Access.RaiseChanged();
            Assert.That((fixture.Usage.UsageReads, fixture.Usage.CacheReads, fixture.Backup.StateReads), Is.EqualTo((4, 1, 3)));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task PodcastRetentionAndConfirmedDeletionAreReachableFromStorage()
    {
        await using var podcasts = await PodcastRig.CreateAsync();
        await podcasts.Refresh.SubscribeAsync(PodcastRig.Link);
        await podcasts.Downloads.EnqueueAsync((await podcasts.Store.EpisodesAsync()).Single());
        await podcasts.Downloads.RunAsync(default);
        var bytes = await podcasts.Downloads.SizeAsync();
        Assert.That(bytes, Is.Positive);
        using var fixture = new SettingsViewFixture(podcasts: podcasts.Downloads);
        var page = new StorageSettingsView(fixture.Model);
        var host = new SheetHost { Page = page };
        var window = DesignTestApp.Show(host);
        try
        {
            var size = Row(page, Strings.Podcasts_Downloads);
            ShellHarness.PumpUntil(() => size.Value == SettingsText.Size(bytes));
            var retention = Row(page, Strings.Podcasts_DeletePlayed);
            Click((Button)retention.FocusTarget);
            Click((Button)Row(host, Strings.Podcasts_KeepPlayed).FocusTarget);
            Assert.That(podcasts.Downloads.Retention, Is.Zero);
            Assert.That(retention.Value, Is.EqualTo(Strings.Podcasts_KeepPlayed));

            Click((Button)Row(page, Strings.Podcasts_DeleteDownloads).FocusTarget);
            Assert.That(VisibleText(host).Select(text => text.Text),
                Does.Contain(Strings.Podcasts_DeleteDownloadsQuestion).And.Contain(Strings.Podcasts_DeleteDownloadsHint));
            Assert.That(await podcasts.Downloads.SizeAsync(), Is.EqualTo(bytes));
            Assert.That(host.TryCloseTop(), Is.True);
            Assert.That(await podcasts.Downloads.SizeAsync(), Is.EqualTo(bytes));

            Click((Button)Row(page, Strings.Podcasts_DeleteDownloads).FocusTarget);
            Click(ButtonNamed(host, Strings.Podcasts_Delete));
            ShellHarness.PumpUntil(() => size.Value == SettingsText.Size(0));
            Assert.That((await podcasts.Store.EpisodesAsync()).Single().Downloaded, Is.False);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase("ru", 1)]
    [TestCase("ru", 2)]
    [TestCase("en", 1)]
    [TestCase("en", 2)]
    public async Task PagesAndAppearanceFitAt360Dp(string language, double scale)
    {
        using var locale = TestLanguage.Use(language);
        using var car = new CarHost();
        await using var taste = await TasteRig.CreateAsync();
        await using var podcasts = await PodcastRig.CreateAsync();
        var playback = new CoordinatorPlayback();
        using var messages = new SnackbarQueue(playback.Clock, new DesignBehaviorTests.Timeout());
        var actions = new RecommendationActions(taste.Reactions, taste.Exposures, taste.Session, taste.Settings, playback, messages,
            NullLogger<RecommendationActions>.Instance);
        var recommendations = new RecommendationSettingsViewModel(actions, new TasteReset(taste.Affinities, taste.Graph),
            new ShellNavigator(new PageRegistry()), messages);
        var store = new TestSettingsStore();
        using var fixture = new SettingsViewFixture(store: store, carMode: car.Mode, recommendations: recommendations,
            podcasts: podcasts.Downloads, language: new SystemLanguage(), equalizer: new EqualizerViewModel(store, new EqualizerStatus()));
        fixture.Backup.Status =
            [new(SnapshotPart.Open, null, null, BackupCodes.IoError), new(SnapshotPart.Private, null, null, BackupCodes.NeedPassword)];
        var root = new SettingsView(fixture.Model);
        var host = new SheetHost();
        var window = DesignTestApp.Show(host, width: 360, font: new DesignControlTests.Font(scale));
        try
        {
            foreach (var page in new SettingsPageView[] { root, new StorageSettingsView(fixture.Model),
                new SoundSettingsView(fixture.Model), new SourcesSettingsView(fixture.Model), new RecommendationsSettingsView(fixture.Model),
                new BackupSettingsView(fixture.Model),
                new MoreSettingsView(fixture.Model), new CarSettingsView(fixture.Model), new AboutSettingsView(fixture.Model) })
            {
                host.Page = page;
                CheckText(page);
            }

            host.Page = root;
            window.UpdateLayout();
            Click((Button)Row(root, Strings.SettingsAppearance).FocusTarget);
            var sheet = Visible<BottomSheet>(host).Single();
            CheckText(sheet);
            Assert.That(Visible<RadioButton>(sheet).Select(radio => AutomationProperties.GetName(radio)),
                Is.EqualTo(new[] { Strings.SettingsSystem, Strings.SettingsLight, Strings.SettingsDark }));
        }
        finally { window.Close(); }

        void CheckText(Control container)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var texts = VisibleText(container).Where(text => text is not PmIcon && !string.IsNullOrWhiteSpace(text.Text)).ToArray();
            Assert.That(texts, Is.Not.Empty);
            var bounds = new List<(TextBlock Text, Rect Rect)>();
            foreach (var text in texts)
            {
                DesignControlTests.AssertInside(text, container);
                Assert.That(text.TextLayout.TextLines.Any(line => line.HasCollapsed), Is.False, text.Text);
                Assert.That(text.TextLayout.Height, Is.LessThanOrEqualTo(text.Bounds.Height + .5), text.Text);
                Assert.That(text.TextLayout.Width, Is.LessThanOrEqualTo(text.Bounds.Width + .5), text.Text);
                var rect = new Rect(text.TranslatePoint(default, container)!.Value,
                    new Size(text.TextLayout.Width, text.TextLayout.Height)).Deflate(.5);
                foreach (var (other, occupied) in bounds)
                    Assert.That(occupied.Intersects(rect), Is.False, $"{other.Text} / {text.Text}");
                bounds.Add((text, rect));
            }
        }
    }

    private sealed class SystemLanguage : IAppLanguage
    {
        public string? Chosen => null;

        public string Current => "en";

        public void OpenSystemSettings() { }
    }
}
