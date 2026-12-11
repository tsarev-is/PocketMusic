using Microsoft.Extensions.DependencyInjection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Downloads;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.Tests.DataSafety;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// The «Загрузки» tab in the shell and its screen: segments, sections, banner, rows, sheets and the header actions.
/// </summary>
public sealed class DownloadsViewTests
{
    private sealed class DetailsPresenter(Func<Player.ITrackDetailsPresenter> presenter) : Player.ITrackDetailsPresenter
    {
        public void Show(long trackId) => presenter().Show(trackId);
    }

    /// <summary>
    /// The shell with the «Загрузки» root over the library of the harness.
    /// </summary>
    private sealed class Screen : IAsyncDisposable
    {
        private Screen(ShellHarness shell, DownloadsViewModel model, DownloadJobStore store, DownloadCoordinator coordinator, FakeBackgroundWork work,
            DownloadRunner runner)
        {
            Runner = runner;
            Shell = shell;
            Model = model;
            Store = store;
            Coordinator = coordinator;
            Work = work;
        }

        public ShellHarness Shell { get; }

        public DownloadsViewModel Model { get; }

        public DownloadJobStore Store { get; }

        public DownloadCoordinator Coordinator { get; }

        public FakeBackgroundWork Work { get; }

        public DownloadRunner Runner { get; }

        /// <summary>
        /// The screen; with <paramref name="replacement"/> its executor hands replacement candidates to the journal, in the
        /// staging of the directories the replacement returns.
        /// </summary>
        public static Screen Create(Action<ShellHarness>? before = null, Func<ShellHarness, FileSwapService>? swaps = null,
            Func<ShellHarness, FileSwapService, DownloadJobStore, IDownloadFiles, (IAppDirectories Directories, DownloadFileReplacement Publisher)>? replacement = null,
            FakeEngine? engine = null)
        {
            DownloadsViewModel? model = null;
            DownloadJobStore? store = null;
            DownloadCoordinator? coordinator = null;
            DownloadRunner? runner = null;
            var work = new FakeBackgroundWork();
            var shell = ShellHarness.Create(configureRoots: (h, roots) =>
            {
                before?.Invoke(h);
                IAppDirectories directories = new AppDirectories(Path.Combine(h.Library.Root, "files"), Path.Combine(h.Library.Root, "nobackup"));
                var files = new FakeDownloadFiles();
                var network = new FakeNetwork();
                store = new DownloadJobStore(h.Library.Writer, h.Library.Time, NullLogger<DownloadJobStore>.Instance);
                var journal = swaps?.Invoke(h);
                DownloadFileReplacement? publisher = null;
                if (journal is not null && replacement is not null)
                    (directories, publisher) = replacement(h, journal, store, files);
                runner = new DownloadRunner(store, engine ?? new FakeEngine(), new FakeVerifier(), new DirectPublishing(() => throw new InvalidOperationException()),
                    h.Library.Storage, network, files, directories, NullLogger<DownloadRunner>.Instance, replacement: publisher);
                coordinator = new DownloadCoordinator(store, runner, work, network, h.Library.Storage, files, directories, h.Settings,
                    NullLogger<DownloadCoordinator>.Instance);
                model = new DownloadsViewModel(coordinator, h.Navigator, h.Settings, h.Library.Storage, announcer: h.Announcer, time: h.Library.Time,
                    details: new DetailsPresenter(() => h.NowPlaying), swaps: journal);
                DownloadsPages.Root(roots, model);
            });
            return new Screen(shell, model!, store!, coordinator!, work, runner!);
        }

        public async Task RefreshAsync()
        {
            await Model.RefreshAsync();
            Settle();
        }

        public void Open()
        {
            Shell.Click("TabButton.Downloads");
            Settle();
        }

        public void Settle()
        {
            Shell.View.FinishTransitions();
            Shell.Pump();
            ShellHarness.Wait(TimeSpan.FromMilliseconds(30));
            Shell.Pump();
        }

        public BottomSheet? Sheet() => Shell.View.GetVisualDescendants().OfType<BottomSheet>().LastOrDefault(s => s.IsEffectivelyVisible && s.IsEnabled);

        public async ValueTask DisposeAsync()
        {
            Model.Dispose();
            await Shell.DisposeAsync();
        }
    }

    private static DownloadRequest Track(string id, string title) => new(DownloadKind.Track, DownloadHarness.Item(id, title));

    [AvaloniaTest]
    public async Task SoulseekQueuePositionAppearsInWaitingAndWifiAndPeerErrorsHaveActions()
    {
        await using var s = Screen.Create();
        var hit = Sources.Soulseek.SoulseekFixture.Hit();
        var (id, _) = await s.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track,
            new DownloadItem("Soulseek", "fake", Core.Sources.Soulseek.SoulseekReference.Address(hit), "Title")));
        await s.Store.ApplyAsync(id, DownloadTrigger.Start);
        await s.Store.ApplyAsync(id, DownloadTrigger.Resolved);
        await s.Store.ApplyAsync(id, DownloadTrigger.TransferCondition, DownloadReason.PeerQueued, j => j with { ErrorDetail = "14" });
        s.Open();
        await s.RefreshAsync();
        Assert.That(s.Shell.View.GetVisualDescendants().OfType<TextBlock>().Any(text =>
            text.Text == "В очереди у пира · позиция 14"), Is.True);
        var surface = s.Shell.Find<Control>("DownloadRowSurface." + id);
        Assert.That(AutomationProperties.GetName(surface!), Does.Not.Contain("14"));
        await s.Store.ApplyAsync(id, DownloadTrigger.TransferCondition, DownloadReason.ConnectionLost);
        await s.RefreshAsync();
        Assert.That(s.Shell.View.GetVisualDescendants().OfType<TextBlock>().Any(text =>
            text.Text == "Соединение потеряно"), Is.True);
        await s.Store.ApplyAsync(id, DownloadTrigger.WaitForNetwork, DownloadReason.WifiRequired);
        await s.RefreshAsync();
        Assert.That(s.Shell.Find<Control>("DownloadAction.NetworkSettings." + id), Is.Not.Null);
        await s.Store.ApplyAsync(id, DownloadTrigger.Fail, DownloadReason.PeerUnavailable);
        await s.RefreshAsync();
        Assert.That(s.Shell.Find<Control>("DownloadAction.OtherSource." + id), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task ATelegramWaitCountsDownOnTheScreenByItsClock()
    {
        await using var s = Screen.Create();
        var (id, _) = await s.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track,
            new DownloadItem("Telegram", "c100/5", "telegram:c100:7100/5", "Кукушка")));
        var end = s.Shell.Library.Time.GetUtcNow() + TimeSpan.FromMinutes(15);
        await s.Store.ApplyAsync(id, DownloadTrigger.WaitForUser, DownloadReason.SourceWait,
            j => j with { ErrorDetail = Core.Sources.Telegram.TelegramDownload.WaitCode(TimeSpan.FromMinutes(15), end) });
        s.Open();
        await s.RefreshAsync();
        Assert.That(s.Model.Rows[id].Status, Is.EqualTo("Telegram попросил подождать · 15 мин"));

        // Nothing changes in the jobs: the minute of the screen alone moves the countdown.
        s.Shell.Library.Time.Advance(TimeSpan.FromMinutes(6));
        s.Settle();
        Assert.That(s.Model.Rows[id].Status, Is.EqualTo("Telegram попросил подождать · 9 мин"));
    }

    [AvaloniaTest]
    public async Task DownloadsTab_IsLastAndBehavesLikeTheOthers()
    {
        await using var s = Screen.Create();
        s.Open();
        Assert.That(s.Shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Downloads));
        Assert.That(s.Shell.Find<Control>("Downloads")?.IsEffectivelyVisible, Is.True);

        // A page inside the tab, then a repeated touch: back to the root.
        s.Shell.Navigator.Open(new SettingsRef());
        s.Settle();
        Assert.That(s.Shell.Shell.SelectedTab.Stack.Pages, Has.Count.EqualTo(2));
        s.Open();
        Assert.That(s.Shell.Shell.SelectedTab.Stack.Pages, Has.Count.EqualTo(1));

        // On the root a repeated touch scrolls to the top.
        var scrolled = 0;
        s.Model.ScrollToTopRequested += () => scrolled++;
        s.Open();
        Assert.That(scrolled, Is.EqualTo(1));

        // «Назад» on the root opens «Главная».
        Assert.That(s.Shell.View.HandleBack(), Is.True);
        s.Settle();
        Assert.That(s.Shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home));
    }

    [AvaloniaTest]
    public async Task AnExpiredReplacementReviewShowsItsExpiryUntilHidden()
    {
        DataSafetyFixture? data = null;
        FileSwapService? swaps = null;
        await using var s = Screen.Create(swaps: h =>
        {
            data = DataSafetyFixture.Over(h.Library);
            return swaps = data.Swaps();
        });
        var old = await data!.Publisher.PublishAsync(data.Share(data.Stage("Старая копия")));
        var track = old.TrackId!.Value;
        var version = (await swaps!.GetVersionAsync(track))!;
        await swaps.ReplaceAsync(new(FileSwapKind.Manual, [new(track, version, data.Stage("Новая копия"), NeedsReview: true)]));
        s.Open();
        await s.RefreshAsync();
        Assert.That(ReviewRow(s).Description, Is.EqualTo("1 трек"));

        data.Library.Time.Advance(TimeSpan.FromDays(30));
        await swaps.ReconcileAsync();
        await s.RefreshAsync();
        var expired = ReviewRow(s);
        Assert.That(expired.Description, Is.EqualTo("Срок решения истёк"));

        Assert.That(expired.FocusTarget, Is.Not.InstanceOf<Button>());
        s.Shell.Click(expired.GetVisualDescendants().OfType<Button>().Single(b =>
            (AutomationProperties.GetName(b) ?? b.Content as string) == "Скрыть"));
        await s.RefreshAsync();
        Assert.That(Rows(s), Is.Empty);

        static IEnumerable<SettingsRow> Rows(Screen s) => s.Shell.View.GetVisualDescendants().OfType<SettingsRow>()
            .Where(row => row.IsEffectivelyVisible && (AutomationProperties.GetName(row.FocusTarget) ?? "").StartsWith("Старая копия", StringComparison.Ordinal));

        static SettingsRow ReviewRow(Screen s) => Rows(s).Single();
    }

    [AvaloniaTest]
    public async Task Badge_ShowsUnfinishedTracksAndHidesAtZero()
    {
        await using var s = Screen.Create();
        var badge = s.Shell.Get<Border>("TabBadge.Downloads");
        var tab = s.Shell.Get<Button>("TabButton.Downloads");
        Assert.That(badge.IsVisible, Is.False);

        var (album, _) = await s.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"));
        await s.Store.EnqueueAsync(Track("v1", "Кукушка"));
        await s.RefreshAsync();

        Assert.Multiple(() =>
        {
            Assert.That(badge.IsVisible, Is.True);
            Assert.That(badge.GetVisualDescendants().OfType<TextBlock>().Single().Text, Is.EqualTo("3"));
            Assert.That(AutomationProperties.GetName(tab), Does.StartWith("Загрузки, 3 активных"));
        });

        foreach (var job in await s.Store.GetAllAsync())
        {
            if (job.Kind == DownloadKind.Track)
            {
                await s.Store.ApplyAsync(job.Id, DownloadTrigger.AlreadyImported);
            }
        }

        await s.RefreshAsync();
        Assert.That(badge.IsVisible, Is.False);
        Assert.That(album, Is.Positive);
    }

    [AvaloniaTest]
    public async Task Segments_StartOnDownloadsAndAreRemembered()
    {
        await using var s = Screen.Create();
        s.Open();
        Assert.That(s.Model.Segment, Is.EqualTo(DownloadSegment.Downloads));
        Assert.That(s.Shell.Get<Control>("DownloadsEmpty").IsEffectivelyVisible, Is.True);

        s.Shell.Click("SegmentWishlist");
        s.Shell.Click("TabButton.Home");
        s.Settle();
        s.Open();

        Assert.Multiple(() =>
        {
            Assert.That(s.Model.Segment, Is.EqualTo(DownloadSegment.Wishlist));
            Assert.That(s.Shell.Get<Control>("WishlistEmpty").IsEffectivelyVisible, Is.True);
            Assert.That(s.Shell.Get<Control>("DownloadList").IsEffectivelyVisible, Is.False);
            Assert.That(s.Shell.Settings.Get(DownloadsViewModel.SegmentKey), Is.EqualTo("Wishlist"));
            Assert.That(new DownloadsViewModel(s.Coordinator, s.Shell.Navigator, s.Shell.Settings).Segment, Is.EqualTo(DownloadSegment.Wishlist),
                "the choice survives a restart");
        });
    }

    [AvaloniaTest]
    public async Task EmptyScreen_FindMusicOpensTheSearch()
    {
        await using var s = Screen.Create();
        s.Open();
        Assert.Multiple(() =>
        {
            Assert.That(s.Shell.Get<Control>("DownloadsEmpty").IsEffectivelyVisible, Is.True);
            Assert.That(s.Shell.Get<Control>("DownloadsToolbar").IsEffectivelyVisible, Is.False);
        });

        s.Shell.Tap(s.Shell.Get<Button>("FindMusicButton"));
        s.Settle();

        Assert.That(s.Shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Search));
    }

    [AvaloniaTest]
    public async Task Sections_AppearInOrderAndEmptyOnesAreLeftOut()
    {
        await using var s = Screen.Create();
        var choice = (await s.Store.EnqueueAsync(Track("v1", "Выбор"))).Id;
        await s.Store.ApplyAsync(choice, DownloadTrigger.NeedsChoice);
        var failed = (await s.Store.EnqueueAsync(Track("v2", "Ошибка"))).Id;
        await s.Store.ApplyAsync(failed, DownloadTrigger.Fail, DownloadReason.Blocked);
        var active = (await s.Store.EnqueueAsync(Track("v3", "Активная"))).Id;
        await s.Store.ApplyAsync(active, DownloadTrigger.Start);
        await s.Store.ApplyAsync(active, DownloadTrigger.Resolved, update: j => j with { BytesDone = 1_000_000, BytesTotal = 4_000_000, Speed = 500_000 });
        await s.Store.EnqueueAsync(Track("v4", "Ждёт"));
        var done = (await s.Store.EnqueueAsync(Track("v5", "Готово"))).Id;
        await s.Store.ApplyAsync(done, DownloadTrigger.AlreadyImported);
        s.Open();
        await s.RefreshAsync();

        // The list builds only the rows on the screen: the order is read from its items, the first headers from the screen.
        var list = s.Shell.Get<Control>("DownloadList");
        var shown = list.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Name?.StartsWith("Section.", StringComparison.Ordinal) == true)
            .OrderBy(t => t.TranslatePoint(default, list)?.Y).Select(t => t.Text).ToList();
        var headers = s.Model.Items.OfType<DownloadSectionHeader>().ToList();
        Assert.Multiple(() =>
        {
            Assert.That(headers.Select(x => DownloadTexts.SectionTitle(x.Section)),
                Is.EqualTo(new[] { "Нужно ваше действие", "Ошибки", "Активные", "Ожидают", "Готово" }));
            Assert.That(shown, Is.Not.Empty);
            Assert.That(shown, Is.EqualTo(headers.Take(shown.Count).Select(x => DownloadTexts.SectionTitle(x.Section))));
            Assert.That(s.Shell.Find<Button>("DownloadAction.ChooseVersion." + choice)?.IsEffectivelyVisible, Is.True);
            Assert.That(s.Model.Rows[failed].Actions, Does.Contain(DownloadAction.Retry));
            Assert.That(headers[^1].CanClear, Is.True, "«Очистить» of «Готово»");
        });
    }

    [AvaloniaTest]
    public async Task Row_ShowsAShortStatusAndTheBytesOnlyWhenOpened()
    {
        await using var s = Screen.Create();
        var id = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        await s.Store.ApplyAsync(id, DownloadTrigger.Start);
        await s.Store.ApplyAsync(id, DownloadTrigger.Resolved, update: j => j with { BytesDone = 12_400_000, BytesTotal = 31_000_000, Speed = 1_200_000, Quality = "Opus 160" });
        s.Open();
        await s.RefreshAsync();
        var transfer = s.Shell.Get<TextBlock>("DownloadTransfer." + id);
        var surface = s.Shell.Get<Button>("DownloadRowSurface." + id);

        Assert.Multiple(() =>
        {
            Assert.That(transfer.IsEffectivelyVisible, Is.False, "bytes and speed are hidden in the closed row");
            Assert.That(AutomationProperties.GetName(surface), Is.EqualTo("Трек „Кукушка“, скачивается"));
            Assert.That(AutomationProperties.GetName(surface), Does.Not.Contain("%"));
            Assert.That(s.Model.Rows[id].Percent, Is.EqualTo("40 %"));
            Assert.That(s.Model.Rows[id].SourceLine, Is.EqualTo("YouTube Music · Opus 160"));
        });

        s.Shell.Click(surface);

        Assert.Multiple(() =>
        {
            Assert.That(transfer.IsEffectivelyVisible, Is.True);
            Assert.That(transfer.Text, Is.EqualTo("12,4 / 31 МБ · 1,2 МБ/с · ~15 с"));
        });
    }

    [AvaloniaTest]
    public async Task ACandidateWaitingForReviewIsNoError_OpensItsReview_AndShowsTheOwnersDecision()
    {
        DataSafetyFixture? data = null;
        var decoder = new Analysis.CopyVerificationStorageTests.Decoder();
        var engine = new FakeEngine();
        await using var s = Screen.Create(swaps: h =>
        {
            data = DataSafetyFixture.Over(h.Library);
            return data.Swaps(verifier: new Core.Analysis.CopyVerifier(decoder, new ReplacementReviewStateTests.Conditions(), h.Library.Time,
                NullLogger<Core.Analysis.CopyVerifier>.Instance), audio: decoder);
        }, replacement: (h, swaps, store, files) => (data!.Directories, new DownloadFileReplacement(h.Library.Writer, swaps, data.Files,
            new NoDecoder(), store, files, data.Directories, h.Library.Storage, h.Library.Tags, h.Library.Events, h.Library.MediaIndex,
            h.Library.ScanGate, NullLogger<DownloadFileReplacement>.Instance)), engine: engine);
        var swaps = data!.Swaps();
        // The track's file says one ISRC and the library another: the copy check asks the owner about any candidate.
        var track = await ReplacementReviewStateTests.PublishWithIsrcConflictAsync(data);
        var version = (await swaps.GetVersionAsync(track))!;
        engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        var waiting = (await s.Coordinator.EnqueueReplacementAsync(track, version, FileSwapKind.Manual, Track("better", "Другая копия")))!.Value;
        await DownloadHarness.RunUntilIdleAsync(s.Runner);
        // Another track's candidate whose sound differs: another recording.
        var second = (await data.Publisher.PublishAsync(data.Share(data.Stage("Звезда")))).TrackId!.Value;
        decoder.Alignment = Analysis.CopyVerdictTests.Agreement with { StartShift = 0, MiddleShift = 0, EndShift = 900 };
        engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        var other = (await s.Coordinator.EnqueueReplacementAsync(second, (await swaps.GetVersionAsync(second))!, FileSwapKind.Manual,
            Track("other", "Ещё копия")))!.Value;
        await DownloadHarness.RunUntilIdleAsync(s.Runner);
        Assert.That((await s.Store.GetAsync(waiting))!.ErrorDetail, Is.EqualTo(FileSwapService.IsrcConflict), "the reason the check found");
        s.Open();
        await s.RefreshAsync();

        var open = s.Shell.Get<Control>("DownloadAction.Open." + waiting);
        var surface = s.Shell.Get<Button>("DownloadRowSurface." + waiting);
        var texts = Texts(s);
        Assert.Multiple(() =>
        {
            Assert.That(Texts(s, "DownloadRow." + waiting), Does.Contain("Ждёт проверки: другой ISRC"));
            Assert.That(Texts(s, "DownloadRow." + other), Does.Contain("Другая запись, замены нет"));
            Assert.That(open.IsEffectivelyVisible, Is.True);
            Assert.That(AutomationProperties.GetName(surface), Does.EndWith(". Открыть"));
            Assert.That(s.Model.Rows[waiting].Actions, Is.EqualTo(new[] { DownloadAction.OpenReview }));
            Assert.That(s.Model.Rows[waiting].IsError, Is.False, "no error mark");
            Assert.That(s.Model.Rows[other].IsError, Is.False);
            Assert.That(texts, Does.Not.Contain(DownloadTexts.SectionTitle(DownloadSection.Errors)));
            Assert.That(texts.Any(t => t.Contains('—') || t.Contains('→')), Is.False);
        });

        // «Открыть» leads to the row in «Нужна проверка»: its sheet with the decision and «Послушать новую».
        var previous = App.Services;
        var listened = new ListenedCopies();
        App.Services = new LayeredServices(new ServiceCollection().AddSingleton<IStagedCopyPreview>(listened).BuildServiceProvider(), previous);
        try
        {
            s.Shell.Click(surface);
            ShellHarness.PumpUntil(() => s.Sheet() is not null);
        }
        finally
        {
            App.Services = previous;
        }
        var sheet = s.Sheet();
        Assert.That(sheet, Is.Not.Null);
        s.Shell.Click(sheet!.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ListenNew"));
        Assert.Multiple(() =>
        {
            Assert.That(listened.Paths.Single(), Does.StartWith(data.Directories.StagingDirectory), "the copy in staging plays");
            Assert.That(sheet.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain("Коды ISRC различаются"));
        });
        s.Shell.Click(sheet!.GetVisualDescendants().OfType<Button>().Single(b =>
            (AutomationProperties.GetName(b) ?? b.Content as string) == "Оставить как есть"));
        ShellHarness.PumpUntil(() => Texts(s, "DownloadRow." + waiting).Contains("Оставлен прежний файл"));

        Assert.Multiple(() =>
        {
            Assert.That(s.Model.Rows[waiting].Actions, Is.EqualTo(new[] { DownloadAction.Open }), "a decided row opens the track");
            Assert.That(data.Library.Read(c => c.Scalar<string>($"SELECT state FROM file_swap WHERE download_job_id={waiting}")), Is.EqualTo("cancelled"));
        });

        static List<string> Texts(Screen s, string? under = null) =>
            (under is null ? s.Shell.View : s.Shell.Get<Control>(under)).GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.Text is not null).Select(t => t.Text!).ToList();
    }

    [AvaloniaTest]
    public async Task AnUncertainCopyIsReplacedOnlyAnyway_AndTheSnackbarNamesOneTrackWithUndo()
    {
        DataSafetyFixture? data = null;
        var decoder = new Analysis.CopyVerificationStorageTests.Decoder();
        var engine = new FakeEngine();
        await using var s = Screen.Create(swaps: h =>
        {
            data = DataSafetyFixture.Over(h.Library);
            return data.Swaps(verifier: new Core.Analysis.CopyVerifier(decoder, new ReplacementReviewStateTests.Conditions(), h.Library.Time,
                NullLogger<Core.Analysis.CopyVerifier>.Instance), audio: decoder);
        }, replacement: (h, swaps, store, files) => (data!.Directories, new DownloadFileReplacement(h.Library.Writer, swaps, data.Files,
            new NoDecoder(), store, files, data.Directories, h.Library.Storage, h.Library.Tags, h.Library.Events, h.Library.MediaIndex,
            h.Library.ScanGate, NullLogger<DownloadFileReplacement>.Instance)), engine: engine);
        var swaps = data!.Swaps();
        var track = (await data.Publisher.PublishAsync(data.Share(data.Stage("Кукушка")))).TrackId!.Value;
        var version = (await swaps.GetVersionAsync(track))!;
        engine.Scripts.Enqueue(DownloadContainerTests.Fixture(DownloadContainerTests.CuedWebm));
        var waiting = (await s.Coordinator.EnqueueReplacementAsync(track, version, FileSwapKind.Manual, Track("better", "Кукушка")))!.Value;
        await DownloadHarness.RunUntilIdleAsync(s.Runner);
        Assert.That(data.Library.Read(c => c.Scalar<string?>($"SELECT error_code FROM file_swap WHERE download_job_id={waiting}")), Is.Null,
            "the check is not sure, without a conflict to name");
        s.Open();
        await s.RefreshAsync();

        var previous = App.Services;
        using var messages = new PocketMusic.DesignSystem.SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout(60));
        App.Services = new LayeredServices(new ServiceCollection().AddSingleton(messages).BuildServiceProvider(), previous);
        try
        {
            s.Shell.Click(s.Shell.Get<Button>("DownloadRowSurface." + waiting));
            ShellHarness.PumpUntil(() => s.Sheet() is not null);
            var labels = s.Sheet()!.GetVisualDescendants().OfType<Button>().Select(b => AutomationProperties.GetName(b) ?? b.Content as string).ToList();
            Assert.That(labels, Does.Contain("Заменить всё равно").And.Not.Contain("Заменить"));

            s.Shell.Click(s.Sheet()!.GetVisualDescendants().OfType<Button>().Single(b =>
                (AutomationProperties.GetName(b) ?? b.Content as string) == "Заменить всё равно"));
            ShellHarness.PumpUntil(() => messages.Current is not null);
        }
        finally
        {
            App.Services = previous;
        }

        Assert.Multiple(() =>
        {
            Assert.That(messages.Current!.Text, Is.EqualTo("Копия заменена"), "one track, not «Копии заменены»");
            Assert.That(messages.Current.Operation, Is.Not.Null, "with «Отменить»");
            Assert.That(data.Library.Read(c => c.Scalar<long>($"SELECT file_id FROM track_file WHERE track_id={track} AND is_primary=1")),
                Is.Not.EqualTo(version.FileId));
        });
    }

    private sealed class ListenedCopies : IStagedCopyPreview
    {
        public List<string> Paths { get; } = [];

        public void Play(string path, string title) => Paths.Add(path);
    }

    private sealed class LayeredServices(IServiceProvider own, IServiceProvider? fallback) : IServiceProvider
    {
        public object? GetService(Type serviceType) => own.GetService(serviceType) ?? fallback?.GetService(serviceType);
    }

    private sealed class NoDecoder : Core.Analysis.IAudioAnalyzer
    {
        public Core.Analysis.AudioMeasurements Analyze(string path, CancellationToken token) => throw new NotSupportedException();
    }

    [AvaloniaTest]
    public async Task ReplacementCandidateRow_NamesItsTrack_AndOpenLeadsToThatTrack()
    {
        await using var s = Screen.Create();
        const long track = 701, file = 702, release = 703;
        const string title = "Кукушка", artist = "Кино";
        var sha = new string('c', 64);
        await s.Shell.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO artist(id,name,name_norm,sort_name) VALUES(704,'Кино','кино','Кино');
            INSERT INTO release(id,title,title_norm,album_artist_id,created_at) VALUES(703,'Группа крови','группа крови',704,1);
            INSERT INTO recording(id,title) VALUES(705,'Кукушка');
            INSERT INTO recording_artist(recording_id,artist_id) VALUES(705,704);
            INSERT INTO track(id,recording_id,release_id,title_norm,added_at) VALUES(701,705,703,'кукушка',1);
            INSERT INTO file(id,path,size,mtime,container,codec,tags_read_at,sha256) VALUES(702,'/music/kukushka.mp3',4000,1,'mp3','mp3',1,@sha);
            INSERT INTO track_file(track_id,file_id,is_primary) VALUES(701,702,1);
            """, ("@sha", sha)));
        var queued = await s.Store.EnqueueReplacementAsync(track, new FileSwapVersion(file, sha), FileSwapKind.Manual, Track("better", "Другая копия"));
        var id = queued!.Value.Id;
        await s.Store.ApplyAsync(id, DownloadTrigger.Start);
        await s.Store.ApplyAsync(id, DownloadTrigger.Downloaded, update: j => j with { StagedFile = "/staging/better.webm" });
        await s.Store.ApplyAsync(id, DownloadTrigger.Verified);
        await s.Store.ApplyAsync(id, DownloadTrigger.Published, update: j => j with { StagedFile = null, Quality = "Opus 160" });
        s.Open();
        await s.RefreshAsync();

        var row = s.Shell.Get<Control>("DownloadRow." + id);
        var texts = row.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
        var open = s.Shell.Get<Control>("DownloadAction.Open." + id);
        Assert.Multiple(() =>
        {
            Assert.That(texts, Does.Contain($"Копия лучше для: {artist} - {title}"));
            Assert.That(texts, Does.Contain("YouTube Music · Opus 160"));
            Assert.That(texts.Any(t => t is not null && (t.Contains('—') || t.Contains('✓') || t.Contains('→'))), Is.False);
            Assert.That(open.IsEffectivelyVisible, Is.True);
        });

        // «Открыть» belongs to the row: a press anywhere on it opens.
        s.Shell.Click("DownloadRowSurface." + id);
        s.Settle();

        Assert.That(s.Shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new AlbumRef(release, track)), "the existing track, not a new one");
    }

    [AvaloniaTest]
    public async Task Album_OpensAndClosesItsTracks()
    {
        await using var s = Screen.Create();
        var (album, _) = await s.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"));
        s.Open();
        await s.RefreshAsync();
        var tracks = (await s.Store.GetAllAsync()).Where(j => j.ParentId == album).Select(j => j.Id).ToList();
        Assert.That(s.Shell.Find<Control>("DownloadRow." + tracks[0]), Is.Null);
        Assert.That(AutomationProperties.GetItemStatus(s.Shell.Get<Button>("DownloadRowSurface." + album)), Is.EqualTo("свёрнуто"));

        var surface = s.Shell.Get<Button>("DownloadRowSurface." + album);
        var bounds = s.Shell.BoundsInWindow(surface);
        Assert.That(bounds.Height, Is.GreaterThanOrEqualTo(48));
        foreach (var corner in new[] { new Avalonia.Point(bounds.Left + 2, bounds.Top + 2), new(bounds.Right - 2, bounds.Top + 2),
                     new(bounds.Left + 2, bounds.Bottom - 2), new(bounds.Right - 2, bounds.Bottom - 2) })
        {
            DesignControlTests.Tap(s.Shell.Window, corner);
            s.Settle();
            Assert.That(tracks.Select(id => s.Shell.Find<Control>("DownloadRow." + id)?.IsEffectivelyVisible), Is.All.True);
            Assert.That(AutomationProperties.GetItemStatus(s.Shell.Get<Button>("DownloadRowSurface." + album)), Is.EqualTo("развёрнуто"));

            s.Shell.Click("DownloadRowSurface." + album);
            Assert.That(s.Shell.Find<Control>("DownloadRow." + tracks[0]), Is.Null);
        }
    }

    [AvaloniaTest]
    public async Task OwnerStop_ShowsTheBannerAndContinueQueuesTheJobs()
    {
        await using var s = Screen.Create();
        var id = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        await s.Store.ApplyAsync(id, DownloadTrigger.UserStop);
        s.Open();
        await s.RefreshAsync();
        Assert.That(s.Shell.Get<Control>("StopBanner").IsEffectivelyVisible, Is.True);

        s.Shell.Click("StopBannerContinue");
        ShellHarness.PumpUntil(() => !s.Shell.Get<Control>("StopBanner").IsEffectivelyVisible && s.Work.Scheduled.Count > 0);

        var continued = await s.Store.GetAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(continued!.State, Is.EqualTo(DownloadState.Queued));
            Assert.That(s.Shell.Get<Control>("StopBanner").IsEffectivelyVisible, Is.False);
            Assert.That(s.Work.Scheduled, Is.Not.Empty);
        });
    }

    [AvaloniaTest]
    public async Task ChoiceSheet_ListsTheCopiesAndTheChoiceQueuesTheJob()
    {
        await using var s = Screen.Create();
        var id = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        await s.Store.ApplyAsync(id, DownloadTrigger.NeedsChoice, update: j => j with
        {
            CandidatesJson = DownloadCandidates.Write([
                new DownloadCandidate("c1", "Кукушка", "Альбомная версия", "Opus 160", "YouTubeMusic", 400_000, "https://music.youtube.com/watch?v=c1"),
                new DownloadCandidate("c2", "Кукушка", "Концерт", "AAC 128", "YouTube", 420_000, "https://youtube.com/watch?v=c2"),
            ]),
        });
        s.Open();
        await s.RefreshAsync();

        s.Shell.Click("DownloadAction.ChooseVersion." + id);
        s.Settle();
        var sheet = s.Sheet();
        Assert.That(sheet, Is.Not.Null);
        var options = sheet!.GetVisualDescendants().OfType<Button>().Where(b => AutomationProperties.GetName(b)?.StartsWith("Кукушка", StringComparison.Ordinal) == true).ToList();
        Assert.Multiple(() =>
        {
            Assert.That(sheet.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Нужен ваш выбор"), Is.True);
            Assert.That(options.Select(AutomationProperties.GetName), Is.EqualTo(new[]
            {
                "Кукушка · Альбомная версия · YouTube Music · Opus 160 · 6:40", "Кукушка · Концерт · YouTube · AAC 128 · 7:00",
            }));
            Assert.That(sheet.GetVisualDescendants().OfType<Button>().Any(b => b.Name == "NoneFitsButton"), Is.True);
        });

        s.Shell.Click(options[1]);
        await s.RefreshAsync();

        var job = await s.Store.GetAsync(id);
        Assert.Multiple(() =>
        {
            Assert.That(job!.State, Is.EqualTo(DownloadState.Queued));
            Assert.That(job.CandidateRef, Is.EqualTo("https://youtube.com/watch?v=c2"));
        });
    }

    [AvaloniaTest]
    public async Task ChoiceSheet_ClosedWithoutAChoice_KeepsTheJobWaiting_AndNoneFitsEndsIt()
    {
        await using var s = Screen.Create();
        var id = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        await s.Store.ApplyAsync(id, DownloadTrigger.NeedsChoice);
        s.Open();
        await s.RefreshAsync();

        s.Shell.Click("DownloadAction.ChooseVersion." + id);
        s.Settle();
        Assert.That(s.Shell.View.HandleBack(), Is.True);
        s.Settle();
        Assert.That((await s.Store.GetAsync(id))!.State, Is.EqualTo(DownloadState.WaitingForUser));

        s.Shell.Click("DownloadAction.ChooseVersion." + id);
        s.Settle();
        s.Shell.Click(s.Sheet()!.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "NoneFitsButton"));
        ShellHarness.PumpUntil(() => s.Store.GetAsync(id).Result!.State == DownloadState.Failed);

        Assert.That((await s.Store.GetAsync(id))!.Reason, Is.EqualTo(DownloadReason.NoMatchingCopy));
    }

    [AvaloniaTest]
    public async Task PauseAll_TurnsIntoResumeAll()
    {
        await using var s = Screen.Create();
        await s.Store.EnqueueAsync(Track("v1", "Кукушка"));
        await s.Store.EnqueueAsync(Track("v2", "Звезда"));
        s.Open();
        await s.RefreshAsync();
        var button = s.Shell.Get<Button>("PauseAllButton");
        Assert.That(button.Content, Is.EqualTo("Пауза всех"));

        s.Shell.Click(button);
        ShellHarness.PumpUntil(() => (string?)button.Content == "Продолжить все");
        Assert.That((await s.Store.GetAllAsync()).Select(j => j.State), Is.All.EqualTo(DownloadState.Paused));

        s.Shell.Click(button);
        ShellHarness.PumpUntil(() => (string?)button.Content == "Пауза всех");
        Assert.That((await s.Store.GetAllAsync()).Select(j => j.State), Is.All.EqualTo(DownloadState.Queued));
    }

    [AvaloniaTest]
    public async Task WifiOnly_SwitchesTheRuleOfEveryJob()
    {
        await using var s = Screen.Create();
        var id = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        s.Open();
        await s.RefreshAsync();
        var row = s.Shell.Get<SettingsRow>("WifiOnlyRow");
        Assert.That(row.IsOn, Is.False);

        s.Shell.Click(row.FocusTarget as Button ?? row.GetVisualDescendants().OfType<Button>().First());
        // The switch updates immediately. Its click handler persists the policy asynchronously.
        ShellHarness.PumpUntil(() => s.Model.WifiOnly && row.IsOn && s.Store.GetAsync(id).Result!.WifiOnly);

        var jobs = await s.Store.GetAllAsync();
        Assert.Multiple(() =>
        {
            Assert.That(row.IsOn, Is.True);
            Assert.That(s.Coordinator.WifiOnly, Is.True);
            Assert.That(jobs.Single().WifiOnly, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task CancelAlbum_AsksWithTheNumberOfTracks()
    {
        await using var s = Screen.Create();
        var (album, _) = await s.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два", "Три"));
        var first = (await s.Store.GetAllAsync()).First(j => j.ParentId == album).Id;
        await s.Store.ApplyAsync(first, DownloadTrigger.AlreadyImported);
        s.Open();
        await s.RefreshAsync();

        s.Shell.Click("DownloadAction.Cancel." + album);
        ShellHarness.PumpUntil(() => s.Sheet() is not null);
        var sheet = s.Sheet()!;
        var texts = sheet.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.That(texts, Does.Contain("Отменить загрузку альбома?").And.Contain("Не скачано 2 трека"));

        s.Shell.Click(sheet.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "KeepDownloadingButton"));
        s.Settle();
        Assert.That((await s.Store.GetAsync(album))!.State, Is.Not.EqualTo(DownloadState.Cancelled));

        s.Shell.Click("DownloadAction.Cancel." + album);
        ShellHarness.PumpUntil(() => s.Sheet() is not null);
        s.Shell.Click(s.Sheet()!.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ConfirmCancelButton"));
        ShellHarness.PumpUntil(() => s.Store.GetAsync(album).Result!.State == DownloadState.Cancelled);

        Assert.That((await s.Store.GetAsync(first))!.State, Is.EqualTo(DownloadState.Imported), "a downloaded track stays in the collection");
    }

    [AvaloniaTest]
    public async Task Done_KeepsSevenDaysAndClearEmptiesIt()
    {
        await using var s = Screen.Create();
        var old = (await s.Store.EnqueueAsync(Track("v1", "Давно"))).Id;
        await s.Store.ApplyAsync(old, DownloadTrigger.AlreadyImported);
        // Eight days ago (the clock of the shell is not moved: its timers would run for every tick of a week).
        await s.Shell.Library.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE download_job SET finished_at = finished_at - @d, updated_at = updated_at - @d, created_at = created_at - @d WHERE id = @id",
            ("@d", (long)TimeSpan.FromDays(8).TotalMilliseconds), ("@id", old)));
        var recent = (await s.Store.EnqueueAsync(Track("v2", "Недавно"))).Id;
        await s.Store.ApplyAsync(recent, DownloadTrigger.AlreadyImported);
        s.Open();
        await s.RefreshAsync();

        Assert.Multiple(() =>
        {
            Assert.That(s.Shell.Find<Control>("DownloadRow." + recent)?.IsEffectivelyVisible, Is.True);
            Assert.That(s.Shell.Find<Control>("DownloadRow." + old), Is.Null, "older than 7 days");
        });

        s.Shell.Click("ClearDoneButton");
        ShellHarness.PumpUntil(() => s.Model.IsEmpty);

        var left = await s.Store.GetAllAsync();
        Assert.Multiple(() =>
        {
            Assert.That(left, Is.Empty);
            Assert.That(s.Shell.Get<Control>("DownloadsEmpty").IsEffectivelyVisible, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task DoneRowShowsTheAcoustIdMismatchAndOpensTrackDetails()
    {
        await using var s = Screen.Create();
        var library = s.Shell.Library;
        var track = await library.IndexAsync(library.Lib("verified.mp3"), new Core.Library.Tags.TagSnapshot { Title = "Песня" });
        var (job, _) = await s.Store.EnqueueAsync(Track("different", "Песня"));
        await s.Store.ApplyAsync(job, DownloadTrigger.AlreadyImported, update: j => j with { TrackId = track.TrackId });
        await library.Writer.ExecuteAsync(c => c.Execute("UPDATE file_analysis SET acoustid_state='other_recording' WHERE file_id=@id", ("@id", track.FileId)));
        s.Open();
        await s.RefreshAsync();
        var row = s.Shell.Get<Control>("DownloadRow." + job);
        Assert.That(row.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain("Проверьте: возможно, другая запись"));
        await s.Model.TouchAsync(s.Model.Items.OfType<DownloadRowModel>().Single(r => r.Id == job));
        ShellHarness.PumpUntil(() => s.Sheet() != null);
        Assert.That(s.Sheet()!.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain(ShellTexts.AboutTrack));
    }

    [AvaloniaTest]
    public async Task FinishedRow_AlignsOpenWithTitleAndShowsOnlyRelevantHeaderActions()
    {
        await using var s = Screen.Create();
        var (id, _) = await s.Store.EnqueueAsync(Track("v1", "Недавно"));
        s.Open();
        await s.RefreshAsync();
        Assert.That(s.Shell.Get<Button>("PauseAllButton").IsEffectivelyVisible, Is.True);
        await s.Store.ApplyAsync(id, DownloadTrigger.AlreadyImported);
        await s.RefreshAsync();

        var title = s.Shell.Get<Control>("DownloadRow." + id).GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Недавно");
        var open = s.Shell.Get<Border>("DownloadAction.Open." + id);
        var clear = s.Shell.Get<Button>("ClearDoneButton");
        var heading = s.Shell.Get<TextBlock>("Section.Done");
        var wifi = s.Shell.Get<Control>("WifiOnlyRow");
        Assert.Multiple(() =>
        {
            Assert.That(s.Shell.Get<Button>("PauseAllButton").IsEffectivelyVisible, Is.False);
            Assert.That(open.TranslatePoint(default, title)!.Value.X, Is.EqualTo(0).Within(1));
            Assert.That(open.Bounds.Height, Is.GreaterThanOrEqualTo(48));
            Assert.That(heading.Classes, Does.Contain("TextTitle2"));
            Assert.That(clear.Classes, Does.Contain("text"));
            Assert.That(clear.Foreground, Is.Not.EqualTo(title.Foreground));
            Assert.That(heading.TranslatePoint(default, wifi)!.Value.Y - wifi.Bounds.Height, Is.LessThan(24));
        });
    }

    [AvaloniaTest]
    public async Task StateChanges_AreSpokenOnceWithoutProgress()
    {
        await using var s = Screen.Create();
        var id = (await s.Store.EnqueueAsync(Track("v1", "Кукушка"))).Id;
        s.Open();
        await s.RefreshAsync();
        await s.Store.ApplyAsync(id, DownloadTrigger.Start);
        await s.Store.ApplyAsync(id, DownloadTrigger.Resolved, update: j => j with { BytesDone = 10, BytesTotal = 40 });
        await s.RefreshAsync();
        await s.Store.ApplyAsync(id, DownloadTrigger.AlreadyImported);
        await s.RefreshAsync();

        Assert.That(s.Shell.Announcer.Messages, Is.EqualTo(new[] { "„Кукушка“: готово" }));
    }

    [AvaloniaTest]
    public async Task NarrowDownloadsAtLargeTypeKeepsTitleActionsAndFeedbackInsideTheRow()
    {
        await using var s = Screen.Create();
        s.Shell.Window.Width = 280;
        DesignSystem.Typography.Apply(s.Shell.Window.Resources, new DesignControlTests.Font(1.3));
        const string title = "Очень длинное название трека, который ещё предстоит скачать";
        var id = (await s.Store.EnqueueAsync(Track("v1", title))).Id;
        s.Open();
        await s.RefreshAsync();

        var row = s.Shell.Get<DownloadRowView>("DownloadRow." + id);
        var surface = s.Shell.Get<ItemSurface>("DownloadRowSurface." + id);
        var label = row.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == title);
        var bounds = s.Shell.BoundsInWindow(row);
        Assert.Multiple(() =>
        {
            Assert.That(label.TextTrimming, Is.EqualTo(Avalonia.Media.TextTrimming.CharacterEllipsis));
            Assert.That(label.Bounds.Width, Is.GreaterThan(0));
            foreach (var action in row.GetVisualDescendants().OfType<Button>().Where(button => button != surface && button.IsEffectivelyVisible))
                Assert.That(s.Shell.BoundsInWindow(action).Right, Is.LessThanOrEqualTo(bounds.Right + .5));
        });
        DesignControlTests.AssertItemFeedback(s.Shell.Window, row, surface);
    }

    [AvaloniaTest]
    public async Task LongList_RealizesOnlyTheVisibleRows()
    {
        await using var s = Screen.Create();
        for (var i = 0; i < 300; i++)
        {
            await s.Store.EnqueueAsync(Track("v" + i, "Трек " + i));
        }

        s.Open();
        await s.RefreshAsync();

        var realized = s.Shell.Get<Control>("DownloadList").GetVisualDescendants().OfType<Control>()
            .Count(c => c.Name?.StartsWith("DownloadRow.", StringComparison.Ordinal) == true);
        Assert.Multiple(() =>
        {
            Assert.That(s.Model.Rows, Has.Count.EqualTo(300));
            Assert.That(realized, Is.InRange(1, 60), "rows outside the screen are not built");
        });
    }

    [AvaloniaTest]
    public async Task TrackOfAnOpenAlbum_IsSpokenWhenItIsDone()
    {
        await using var s = Screen.Create();
        var (album, _) = await s.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"));
        var first = (await s.Store.GetAllAsync()).First(j => j.ParentId == album).Id;
        s.Open();
        await s.RefreshAsync();
        s.Shell.Click("DownloadRowSurface." + album);

        await s.Store.ApplyAsync(first, DownloadTrigger.AlreadyImported);
        await s.RefreshAsync();

        Assert.That(s.Shell.Announcer.Messages, Does.Contain("„Раз“: готово"));
    }
}
