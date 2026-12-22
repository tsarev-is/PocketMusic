using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Recommendations.Stats;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Shell;
using PocketMusic.Stats;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Stats;

public sealed class StatisticsViewTests
{
    private static readonly ListeningReport Sample = new(45_600_000, 12400, 2, true,
        [new(2, "Земфира", 2)], [new(3, "Альбом", 1)], [new(4, "Первый", 2), new(1, "Второй", 1)]);

    private sealed class Source : IStatistics
    {
        public Func<ListeningPeriod, CancellationToken, Task<ListeningReport>> Listen = (_, _) => Task.FromResult(Sample);
        public RecommendationReport Report = new(Enum.GetValues<RecommendationSurface>().Select(s => new SurfaceMetrics(s)).ToArray(), null, null);
        public List<ListeningPeriod> Days { get; } = [];
        public List<RecommendationPeriod> Weeks { get; } = [];

        public Task<ListeningReport> ListeningAsync(ListeningPeriod period, CancellationToken token)
        {
            Days.Add(period);
            return Listen(period, token);
        }

        public Task<RecommendationReport> RecommendationsAsync(RecommendationPeriod period, CancellationToken token)
        {
            Weeks.Add(period);
            return Task.FromResult(Report);
        }
    }

    private static StatisticsViewModel Open(ShellHarness shell, Source source)
    {
        StatisticsView.Register(shell.Navigator.Pages, () => new StatisticsViewModel(source, shell.Settings, shell.Navigator,
            shell.Shell, shell.Playback, shell.Library.Time, NullLogger<StatisticsViewModel>.Instance));
        var button = shell.Get<Button>("StatisticsButton");
        Assert.That(AutomationProperties.GetName(button), Is.EqualTo("Статистика"));
        Assert.That(((PmIcon)button.Content!).Text, Is.EqualTo(Icons.BarChart));
        shell.Click(button);
        shell.View.FinishTransitions();
        shell.Pump();
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.TypeOf<StatisticsRef>());
        return (StatisticsViewModel)shell.Shell.SelectedTab.Stack.Top.ViewModel;
    }

    private static T[] Controls<T>(ShellHarness shell) where T : Control =>
        shell.Shell.SelectedTab.Stack.Top.View!.GetVisualDescendants().OfType<T>().Where(t => t.IsEffectivelyVisible).ToArray();

    private static Chip Period(ShellHarness shell, string label) =>
        Controls<Chip>(shell).Single(c => AutomationProperties.GetName(c)!.StartsWith(label, StringComparison.Ordinal));

    [AvaloniaTest]
    public async Task HomeOpensThirtyDaysAndEachSegmentRemembersItsOwnPeriod()
    {
        await using var shell = ShellHarness.Create();
        var source = new Source();
        var first = Open(shell, source);
        Assert.That(Period(shell, "30 дней").Selected, Is.True);
        Assert.That(Controls<Chip>(shell), Has.Length.EqualTo(4));
        Assert.That(source.Days.Single(), Is.EqualTo(ListeningPeriod.Month));
        Assert.That(Controls<Skeleton>(shell), Is.Empty);
        shell.Click(Period(shell, "Год"));
        Assert.That(source.Days.Last(), Is.EqualTo(ListeningPeriod.Year));
        Assert.That(shell.Shell.SelectedTab.Stack.Top.ViewModel, Is.SameAs(first));
        shell.Click("StatsRecommendations");
        Assert.That(Controls<Chip>(shell), Has.Length.EqualTo(2));
        shell.Click(Period(shell, "4 недели"));
        Assert.That(source.Weeks, Is.EqualTo(new[] { RecommendationPeriod.Week, RecommendationPeriod.FourWeeks }));
        shell.Shell.HandleBack();
        shell.View.FinishTransitions();
        shell.Pump();
        var reopened = Open(shell, source);
        Assert.That(reopened, Is.Not.SameAs(first));
        Assert.That(Period(shell, "4 недели").Selected, Is.True);
        Assert.That(source.Weeks.Last(), Is.EqualTo(RecommendationPeriod.FourWeeks));
        shell.Click("StatsListening");
        Assert.That(Period(shell, "Год").Selected, Is.True);
        shell.Click(Period(shell, "Год"));
        Assert.That(Period(shell, "Год").Selected, Is.True);
    }

    [AvaloniaTest]
    public async Task ListeningPeriodChipsWrapAndRemainFullyVisibleAtDoubleScale()
    {
        await using var shell = ShellHarness.Create(width: 360, fontScale: 2);
        var model = Open(shell, new Source());
        var labels = new[] { "7 дней", "30 дней", "Год", "Всё время" };
        var chips = labels.Select(label => Period(shell, label)).ToArray();
        Assert.That(chips.Select(chip => shell.BoundsInWindow(chip).Top).Distinct().Count(), Is.EqualTo(2));
        for (var i = 0; i < chips.Length; i++)
        {
            var chip = chips[i];
            var bounds = shell.BoundsInWindow(chip);
            var label = chip.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == labels[i]);
            Assert.That(bounds.Left, Is.GreaterThanOrEqualTo(0));
            Assert.That(bounds.Right, Is.LessThanOrEqualTo(360));
            Assert.That(label.TextLayout.Width, Is.LessThanOrEqualTo(label.Bounds.Width + 1));
            Assert.That(label.TextLayout.Height, Is.LessThanOrEqualTo(label.Bounds.Height + 1));
            shell.Tap(chip);
        }
        Assert.That(model.Days, Is.EqualTo(ListeningPeriod.All));
    }

    [AvaloniaTest]
    public async Task EmptyPeriodKeepsChipsAndNoHistoryOpensLibrary()
    {
        await using var shell = ShellHarness.Create();
        var source = new Source { Listen = (period, _) => Task.FromResult(new ListeningReport(0, 0, 0, period != ListeningPeriod.All, [], [], [])) };
        Open(shell, source);
        shell.Click(Period(shell, "7 дней"));
        Assert.That(Controls<TextBlock>(shell).Any(t => t.Text == "За этот период прослушиваний нет"), Is.True);
        shell.Click(Period(shell, "Всё время"));
        var labels = Controls<TextBlock>(shell).Select(t => t.Text).ToArray();
        Assert.That(labels, Does.Contain("Пока нечего показывать"));
        Assert.That(labels, Does.Contain("Статистика появится после первых прослушиваний"));
        shell.Tap(Controls<Button>(shell).Single(b => b.Content as string == "К библиотеке"));
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library));
        source.Listen = (_, _) => Task.FromResult(Sample);
        shell.Shell.SelectTab(TabId.Home);
        shell.Pump();
        Assert.That(Controls<TextBlock>(shell).Any(t => t.Text?.Contains("12\u00a0400 прослушиваний") == true), Is.True);
        Assert.That(Period(shell, "Всё время").Selected, Is.True);
    }

    [AvaloniaTest]
    public async Task SlowReadReservesRoomAndACancelledResultCannotOverwriteTheNewPeriod()
    {
        await using var shell = ShellHarness.Create();
        var slow = new TaskCompletionSource<ListeningReport>();
        var cancelled = CancellationToken.None;
        var source = new Source
        {
            Listen = (period, token) =>
            {
                if (period != ListeningPeriod.Month) return Task.FromResult(Sample);
                cancelled = token;
                return slow.Task;
            },
        };
        var model = Open(shell, source);
        shell.Library.Time.Advance(TimeSpan.FromMilliseconds(149));
        shell.Pump();
        Assert.That(Controls<Skeleton>(shell), Is.Empty);
        shell.Library.Time.Advance(TimeSpan.FromMilliseconds(2));
        ShellHarness.RunUntil(() => model.State == ReportState.Skeleton);
        shell.Pump();
        Assert.That(Controls<Skeleton>(shell).Length, Is.GreaterThan(1));
        var top = shell.BoundsInWindow(Controls<Skeleton>(shell).First()).Top;
        shell.Click(Period(shell, "Всё время"));
        Assert.That(cancelled.IsCancellationRequested, Is.True);
        slow.SetResult(new(0, 0, 0, false, [], [], []));
        shell.Pump();
        Assert.That(model.State, Is.EqualTo(ReportState.Ready));
        Assert.That(Controls<Skeleton>(shell), Is.Empty);
        var summary = Controls<TextBlock>(shell).Single(text => text.Classes.Contains("TextDisplay"));
        Assert.That(shell.BoundsInWindow(summary).Top, Is.EqualTo(top).Within(5), "the total stands where its placeholder stood");
        Assert.That(AutomationProperties.GetName(summary), Is.EqualTo("12 часов 40 минут, 12\u00a0400 прослушиваний, 2 исполнителя"));
    }

    [AvaloniaTest]
    public async Task RetryRecoversFromReadErrorWithoutChangingPlayback()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        var before = shell.Playback.Calls.Count;
        var source = new Source { Listen = (_, _) => Task.FromException<ListeningReport>(new IOException()) };
        var model = Open(shell, source);
        Assert.That(Controls<ErrorState>(shell), Has.Length.EqualTo(1));
        Assert.That(Controls<TextBlock>(shell).Any(t => t.Text == "Не удалось посчитать статистику"), Is.True);
        source.Listen = (_, _) => Task.FromResult(Sample);
        shell.Tap(Controls<Button>(shell).Single(b => b.Content as string == "Повторить"));
        Assert.That(model.State, Is.EqualTo(ReportState.Ready));
        Assert.That(shell.Playback.Calls.Count, Is.EqualTo(before));
        Assert.That(shell.Playback.State.IsPlaying, Is.True);
    }

    [AvaloniaTest]
    public async Task PlayingAndReturningFromAnArtistOrAnotherTabKeepsRowsAndScrollDuringRefresh()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        var report = Sample with
        {
            TopArtists = Enumerable.Range(1, 10).Select(i => new TopEntry(i, $"Группа {i}", 11 - i)).ToArray(),
        };
        var source = new Source { Listen = (_, _) => Task.FromResult(report) };
        var model = Open(shell, source);
        shell.Click(Period(shell, "Всё время"));
        var rows = model.Rows;
        var list = shell.Get<ListBox>("StatsRows");
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().Single();
        scroll.Offset = new(0, 160);
        shell.Pump();
        var offset = scroll.Offset;
        Assert.That(offset.Y, Is.GreaterThan(0));
        var artist = Controls<ItemSurface>(shell).Single(row => AutomationProperties.GetName(row)!.Contains("Группа 4"));
        shell.Tap(artist);
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new ArtistRef(4)));
        ShellHarness.RunUntil(() => !list.IsAttachedToVisualTree());
        shell.Shell.HandleBack();
        shell.View.FinishTransitions();
        shell.Pump();
        Assert.That(model.Rows, Is.SameAs(rows));
        Assert.That(shell.Get<ListBox>("StatsRows").ItemsSource, Is.SameAs(rows));
        Assert.That(scroll.Offset, Is.EqualTo(offset));

        var update = new TaskCompletionSource<ListeningReport>();
        source.Listen = (_, _) => update.Task;
        shell.Shell.SelectTab(TabId.Library);
        shell.Shell.SelectTab(TabId.Home);
        shell.Library.Time.Advance(TimeSpan.FromMilliseconds(200));
        shell.Pump();
        Assert.That(model.Rows, Is.SameAs(rows));
        Assert.That(Controls<Skeleton>(shell), Is.Empty);
        Assert.That(scroll.Offset, Is.EqualTo(offset));
        update.SetResult(report with { Plays = 12401 });
        ShellHarness.RunUntil(() => model.Rows != rows);
        shell.Pump();
        Assert.That(((Readout)model.Rows[0]).Detail, Does.Contain("12\u00a0401"));
        Assert.That(scroll.Offset, Is.EqualTo(offset));
        Assert.That(shell.Playback.State.IsPlaying, Is.True);
    }

    [AvaloniaTest]
    public async Task RankedRowsOpenOnHomeAndPlayTheWholeTopFromTheTappedTrack()
    {
        await using var shell = ShellHarness.Create(height: 1100);
        Open(shell, new Source());
        ItemSurface Row(string name) => Controls<ItemSurface>(shell).Single(b => AutomationProperties.GetName(b)!.Contains(name));
        foreach (var (name, target) in new (string, NavRef)[] { ("Земфира", new ArtistRef(2)), ("Альбом", new AlbumRef(3)) })
        {
            var row = Row(name);
            Assert.That(row.Bounds.Width, Is.EqualTo(shell.Get<ListBox>("StatsRows").Bounds.Width).Within(1));
            shell.Tap(row);
            Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
            Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(target));
            shell.Shell.HandleBack();
            shell.View.FinishTransitions();
            shell.Pump();
        }
        var track = Row("Второй");
        Assert.That(ControlAutomationPeer.CreatePeerForElement(track).GetName(), Is.EqualTo("2. Трек „Второй“, 1 прослушивание"));
        shell.Tap(track);
        Assert.That(shell.Playback.LastContext!.TrackIds, Is.EqualTo(new[] { 4, 1 }));
        Assert.That(shell.Playback.LastContext.StartIndex, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task WhatWasHeardOnlyByStreamsIsNoButton()
    {
        await using var shell = ShellHarness.Create(height: 1100);
        var report = Sample with { TopArtists = [new(-5, "Из сети", 3), new(2, "Земфира", 2)], TopTracks = [new(-7, "Поток", 3, "Из сети"), new(1, "Второй", 1)] };
        Open(shell, new Source { Listen = (_, _) => Task.FromResult(report) });

        Assert.That(Controls<ItemSurface>(shell).Select(row => AutomationProperties.GetName(row)!), Has.Exactly(3).Items.And.None.Contain("Из сети"));
        var names = Controls<TextBlock>(shell).Select(AutomationProperties.GetName).ToArray();
        Assert.That(names, Does.Contain("1. Исполнитель „Из сети“, 3 прослушивания").And.Contain("1. Трек „Поток“, Из сети, 3 прослушивания"));
        var row = Controls<ItemSurface>(shell).Single(b => AutomationProperties.GetName(b)!.Contains("Второй"));
        shell.Tap(row);
        Assert.That((shell.Playback.LastContext!.TrackIds, shell.Playback.LastContext.StartIndex), Is.EqualTo((new long[] { 1 }, 0)));
    }

    [AvaloniaTest]
    public async Task MetricsSpeakOnceAndWrapAtDoubleScale()
    {
        await using var shell = ShellHarness.Create(width: 360, height: 1300, fontScale: 2);
        var source = new Source
        {
            Report = new([new(RecommendationSurface.MyRadio, 340, 340, 61, 207, 14, 3, 2),
                new(RecommendationSurface.ForgottenFavorites, 30), new(RecommendationSurface.SmartShuffle)], null, null),
        };
        var model = Open(shell, source);
        shell.Click("StatsRecommendations");
        var row = Controls<SettingsRow>(shell).First();
        var radio = row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == row.Description);
        var peer = ControlAutomationPeer.CreatePeerForElement(row.FocusTarget);
        Assert.That(peer.GetChildren(), Is.Empty);
        Assert.That(peer.GetName(), Is.EqualTo("Моё радио: 340 показов, ранние скипы 18 процентов, дослушано 61 процент, сохранено 4,1 на 100, отклонено 0,9 на 100, новых исполнителей 2"));
        Assert.That(radio.TextWrapping, Is.EqualTo(TextWrapping.Wrap));
        Assert.That(radio.TextTrimming, Is.EqualTo(TextTrimming.None));
        Assert.That(radio.MaxLines, Is.Zero);
        Assert.That(radio.FontSize, Is.EqualTo(new DesignControlTests.Font(2).ToDip(13)));
        Assert.That(radio.TextLayout.TextLines.Count, Is.GreaterThan(4));
        Assert.That(radio.TextLayout.Height, Is.LessThanOrEqualTo(radio.Bounds.Height + 1));
        Assert.That(radio.Bounds.Width, Is.LessThanOrEqualTo(328));
        var rows = model.Rows.OfType<Readout>().ToArray();
        Assert.That(rows[0].Detail, Does.Contain("18\u00a0%").And.Contain("61\u00a0%").And.Not.Contain("мало данных"));
        Assert.That(rows[1].Detail, Does.Contain("мало данных, выводы рано"));
        Assert.That(rows[2].Detail, Is.EqualTo("Нет показов"));
        Assert.That(rows.Select(r => r.Detail), Does.Contain("Нужно больше истории: минимум 4 недели"));
        Assert.That(rows.Select(r => r.Detail), Does.Contain("Внешних рекомендаций пока не было"));
    }

    [Test]
    public void AllTimeKeepsHoursAndMinutesEvenAcrossDays()
    {
        var summary = StatsText.Totals(Sample with { PlayedMs = 1000L * 3600000 + 300000 });
        Assert.That(summary.Title, Is.EqualTo("1\u00a0000 ч 5 мин"));
        Assert.That(summary.Speech, Does.StartWith("1\u00a0000 часов 5 минут"));
    }

    [AvaloniaTest]
    public async Task ComparisonShowsBothRatesAndDateAndPopularityUsesTwoDenominators()
    {
        await using var shell = ShellHarness.Create(height: 1200);
        var source = new Source
        {
            Report = new([], new(shell.Library.Time.GetUtcNow().AddDays(-1), .23m, .15m),
                new([12, 12, 12, 12, 6, 6], [3, 1, 1, 1, 1, 2])),
        };
        Open(shell, source);
        shell.Click("StatsRecommendations");
        var speech = Controls<SettingsRow>(shell).Select(t => ControlAutomationPeer.CreatePeerForElement(t.FocusTarget).GetName()).ToArray();
        Assert.That(speech.Any(s => s.Contains("Рекомендации угадали 23 процента, базовая линия 15 процентов") &&
            s.Contains("частота исполнителя") && s.Contains("вчера")), Is.True);
        Assert.That(speech.Any(s => s.Contains("Рекомендовано: малоизвестное 20 процентов") && s.Contains("очень популярное 10 процентов, нет данных 10 процентов")), Is.True);
        Assert.That(speech.Any(s => s.Contains("Сохранено: малоизвестное 33 процента") && s.Contains("нет данных 22 процента")), Is.True);
        Assert.That(speech, Does.Contain("Популярность не участвует в ранжировании."));
    }
}
