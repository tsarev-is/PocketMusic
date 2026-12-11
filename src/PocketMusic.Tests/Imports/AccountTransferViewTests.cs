using Avalonia;
using Avalonia.Interactivity;
using Avalonia.Threading;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.DesignSystem;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Metadata;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Home;
using PocketMusic.Imports;
using PocketMusic.Shell;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;
using static PocketMusic.Tests.Imports.AccountTransferTests;

namespace PocketMusic.Tests.Imports;

public sealed class AccountTransferViewTests
{
    private sealed class Picker : IHistoryFilePicker
    {
        public Task<HistoryFileChoice?> PickAsync() => Task.FromResult<HistoryFileChoice?>(null);
    }

    private sealed class Navigator : INavigator
    {
        public NavRef? Opened { get; private set; }
        public bool CanOpen(NavRef target) => true;
        public bool Open(NavRef target)
        {
            Opened = target;
            return true;
        }
    }

    private static AccountTransferViewModel Model(AccountTransferService service) =>
        new(service, new Picker(), new LocalFileSystem(), new TestLog().For<AccountTransferViewModel>());

    [Test]
    public void SpotifyExampleNumbersUseOccurrencesAndRussianLabels()
    {
        var summary = AccountTransferTexts.Summary(new(14, 2100, 40, 380, 960, 210, 150, 170), ExportArchiveKind.SpotifyAccount);
        Assert.That(summary, Is.EqualTo("14 плейлистов · 2\u00A0100 треков найдено · 40 проверьте · 380 нет в коллекции · 960 сохранённых · 210 альбомов (150 есть, 60 нет) · 170 исполнителей"));
    }

    [AvaloniaTest]
    public async Task ColdHomeKeepsItsPlaceholdersAndOpensTheInterruptedTransfer()
    {
        await using var library = await HistoryLibrary.Create();
        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO transfer_batch(batch_key,source,file_hash,created_at,state)
            VALUES('old-process','spotify','sample',1,'started')
            """));
        var navigator = new Navigator();
        var source = new FakeHomeSource { Pending = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using var model = new HomeViewModel(source, navigator, accountTransfers: Service(library));
        var window = DesignTestApp.Show(new HomeView(model));
        try
        {
            var banner = ShellHarness.Find<SettingsRow>(window, "HomeTransferInterrupted")!;
            var recent = ShellHarness.Find<Control>(window, "RecentShelf")!;
            Assert.That(banner.IsEffectivelyVisible, Is.False);
            Assert.That(recent.GetVisualDescendants().OfType<Skeleton>().Count(), Is.EqualTo(3));

            source.Pending.SetResult(source.Snapshot);
            Assert.That(await WaitFor(() => banner.IsEffectivelyVisible), Is.True);
            Assert.That(recent.GetVisualDescendants().OfType<Skeleton>(), Is.Empty);
            Click((Button)banner.FocusTarget);
            Assert.That(navigator.Opened, Is.EqualTo(new AccountTransferRef()));
        }
        finally
        {
            source.Pending.TrySetResult(source.Snapshot);
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task IntroPreviewQuestionsToggleRemovedAndNothingNew()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var model = Model(service);
        var navigator = new Navigator();
        var view = new AccountTransferView(model, new("spotify"), navigator);
        var window = DesignTestApp.Show(view);
        try
        {
            await model.LoadPastAsync();
            Assert.That(window.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text?.Contains("privacy@spotify.com") == true), Is.True);
            var original = await service.PlanAsync(Export([new("Road", [Track("First")])]));
            var batch = (await service.ApplyAsync(original, Select(original)))!;
            var repeat = await service.PlanAsync(original.Export);
            model.ShowPlan(repeat);
            Assert.That(ShellHarness.Find<Button>(window, "TransferApply"), Is.Null);
            Assert.That(window.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == AccountTransferTexts.NothingNew), Is.True);

            var changed = await service.PlanAsync(Export([new("Road", [Track("First"), Track("Second")])]));
            model.ShowPlan(changed);
            var apply = ShellHarness.Find<Button>(window, "TransferApply")!;
            Assert.That(apply.IsEnabled, Is.False);
            Assert.That(ShellHarness.Find<TextBlock>(window, "TransferApplyHint")!.Text, Does.Contain("плейлистах (1)"));
            var question = window.GetVisualDescendants().OfType<SettingsRow>()
                .First(row => AutomationProperties.GetName(row.FocusTarget)?.Contains("Это тот же плейлист") == true);
            Assert.That(AutomationProperties.GetName(question.FocusTarget), Does.Contain("Road"));
            Assert.That(model.ChoosePlaylist(changed.Playlists[0], changed.Playlists[0].Candidates[0].Id), Is.True);
            Assert.That(apply.IsEnabled, Is.True);
            Assert.That(apply.Content, Is.EqualTo("Перенести (1)"));
            Assert.That(AutomationProperties.GetName(apply), Is.EqualTo("Перенести (1)"));
            Assert.That(model.Hearts && model.Wishlist, Is.True);

            await service.RemoveAsync(batch.Batch);
            model.ShowPlan(await service.PlanAsync(original.Export));
            apply = ShellHarness.Find<Button>(window, "TransferApply")!;
            Assert.That(apply.IsEnabled, Is.False);
            Assert.That(ShellHarness.Find<TextBlock>(window, "TransferApplyHint")!.Text, Is.EqualTo(AccountTransferTexts.SelectItems));
            Assert.That(window.GetVisualDescendants().OfType<SettingsRow>()
                .Any(row => AutomationProperties.GetName(row.FocusTarget)?.Contains(AccountTransferTexts.PreviouslyRemoved) == true), Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task PlaylistSheetSpokenNamesUseRowsAndIncludeMatchState()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Known");
        var service = Service(library);
        var model = Model(service);
        var host = new SheetHost { Page = new AccountTransferView(model, new(), new Navigator()) };
        var window = DesignTestApp.Show(host);
        try
        {
            model.ShowPlan(await service.PlanAsync(Export([new("Road", [Track("Known"), Track("Unknown", artist: "Synthetic artist")])])));
            Click(FindRow(window, "Road")!);
            Assert.That(await WaitFor(() => FindRow(host.Current, "Unknown") is not null), Is.True);
            Assert.That(AutomationProperties.GetName(FindRow(host.Current, "Unknown")!), Does.Contain("нет в коллекции"));
            Assert.That(AutomationProperties.GetName(FindRow(host.Current, "Known")!), Does.Contain("в коллекции"));
            AssertRowPeers(host.Current!);
        }
        finally
        {
            window.Close();
        }
    }

    private static void AssertRowPeers(Control root)
    {
        var list = root.GetVisualDescendants().OfType<RowListBox>().Single();
        var hosts = list.GetVisualDescendants().OfType<ListBoxItem>().ToArray();
        Assert.That(hosts, Is.Not.Empty);
        foreach (var host in hosts)
        {
            Assert.That(host.Classes, Does.Contain("row-host"));
            Assert.That(host.GetVisualDescendants().OfType<ContentPresenter>().First().Name, Is.EqualTo("RowHostContent"));
            Assert.That(ControlAutomationPeer.CreatePeerForElement(host).GetName(), Is.Empty);
        }
        var actions = list.GetVisualDescendants().OfType<SettingsRow>().Select(row => row.FocusTarget).OfType<Button>();
        Assert.That(actions.All(row => row is ItemSurface && row.Classes.Contains("row") && !row.Classes.Contains("card")), Is.True);
        var names = GetNames(ControlAutomationPeer.CreatePeerForElement(list)).ToArray();
        Assert.That(names, Has.None.Contains("{"));

        static IEnumerable<string> GetNames(AutomationPeer peer)
        {
            yield return peer.GetName();
            foreach (var child in peer.GetChildren())
                foreach (var name in GetNames(child))
                    yield return name;
        }
    }

    [AvaloniaTest]
    public async Task SharedArchiveOffersModesAndCancellationDoesNotWrite()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var archive = Zip(library, "shared.zip", ("YourLibrary.json", Fixture("spotify-albums.json")));
        var model = Model(service);
        var target = new AccountTransferRef(File: new("shared.zip", archive), SharedChoice: true);
        model.Initialize(target);
        var navigator = new Navigator();
        var host = new SheetHost { Page = new AccountTransferView(model, target, navigator) };
        var window = DesignTestApp.Show(host);
        try
        {
            Assert.That(host.Current, Is.Not.Null);
            var names = host.Current!.GetVisualDescendants().OfType<SettingsRow>()
                .Select(row => AutomationProperties.GetName(row.FocusTarget)).ToArray();
            Assert.That(names.Any(name => name?.Contains(AccountTransferTexts.Transfer) == true), Is.True);
            Assert.That(names.Any(name => name?.Contains(AccountTransferTexts.History) == true), Is.True);
            var read = model.ReadAsync(target.File!);
            model.Cancel();
            await read;
            Assert.That(model.Phase, Is.EqualTo(AccountTransferPhase.Intro));
            Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT count(*) FROM transfer_batch")), Is.Zero);
            Assert.That(await service.RecoverAsync(), Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public void TakeoutSummaryUsesSongsAndSubscriptions()
    {
        Assert.That(AccountTransferTexts.Summary(new(0, 0, 0, 0, 0, 0, 0, 0), ExportArchiveKind.Takeout),
            Is.EqualTo("Плейлистов в архиве нет · Сохранённых песен в архиве нет · Альбомов в архиве нет · Подписок в архиве нет"));
        Assert.That(AccountTransferTexts.Summary(new(0, 0, 0, 0, 2, 0, 0, 1), ExportArchiveKind.Takeout),
            Does.Contain("2 сохранённые песни").And.Contain("1 подписка"));
    }

    [AvaloniaTest]
    public async Task PreviewShowsSkippedPodcastAndTakeoutLimitations()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var model = Model(service);
        var window = DesignTestApp.Show(new AccountTransferView(model, new(), new Navigator()));
        try
        {
            model.ShowPlan(await service.PlanAsync(Export(albums: [new("Artist", "Album", null)]) with { Podcasts = 1 }));
            Assert.That(await WaitFor(() => TextPresent(window, "Пропущено: 1 подкаст")), Is.True);

            model.ShowPlan(await service.PlanAsync(Export(artists: [new("Channel", "UCchannel")], kind: ExportArchiveKind.Takeout)));
            Assert.That(TextPresent(window, AccountTransferTexts.TakeoutGaps), Is.True);
            Assert.That(ShellHarness.Find<TextBlock>(window, "TransferSummary")!.Text, Does.Contain("Сохранённых песен в архиве нет"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task SharedModeChoiceWithoutASheetSurvivesLoadingPastTransfers()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var plan = await service.PlanAsync(Export(albums: [new("Artist", "Album", null)]));
        await service.ApplyAsync(plan, Select(plan));
        var path = Zip(library, "shared.zip", ("YourLibrary.json", Fixture("spotify-albums.json")));
        var target = new AccountTransferRef(File: new("shared.zip", path), SharedChoice: true);
        var model = Model(service);
        model.Initialize(target);
        var navigator = new Navigator();
        var window = DesignTestApp.Show(new AccountTransferView(model, target, navigator));
        try
        {
            Assert.That(await WaitFor(() => model.Past.Count == 1), Is.True);
            Assert.That(FindRow(window, AccountTransferTexts.Transfer), Is.Not.Null);
            Click(FindRow(window, AccountTransferTexts.History)!);
            Assert.That(navigator.Opened, Is.EqualTo(new HistoryImportRef(path, false, "shared.zip")));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task FailedRemovalPreviewSetsAnErrorMessage()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var model = Model(service);
        await library.Writer.ExecuteAsync(c => c.Execute("DROP TABLE transfer_entry"));
        Assert.That(await model.PreviewRemovalAsync("example"), Is.Null);
        Assert.That(model.Message, Is.EqualTo("Не удалось показать, что будет удалено"));
    }

    [AvaloniaTest]
    public async Task ArtistsOpenOnTakeoutAndSupportUndoWithoutOfferingAFollow()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var log = new TestLog();
        var model = new TransferredArtistsViewModel(service, log.For<TransferredArtistsViewModel>());
        using var messages = new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout());
        var host = new SheetHost { Page = new TransferredArtistsView(model, new(), new Navigator(), messages) };
        var window = DesignTestApp.Show(host);
        try
        {
            Assert.That(await WaitFor(() => TextPresent(window, "Пока пусто")), Is.True);
            var plan = await service.PlanAsync(Export(artists: [new("Test channel", "UCsample")], kind: ExportArchiveKind.Takeout));
            await service.ApplyAsync(plan, Select(plan, removed: true));
            await model.LoadAsync(null);
            Assert.That(model.Source, Is.EqualTo("youtube_music"));
            Assert.That(await WaitFor(() => TextPresent(window, "Test channel")), Is.True);
            AssertRowPeers(window);
            Assert.That(FindButton(window, "Подписаться"), Is.Null);
            Assert.That(library.Network.Creations, Is.Zero);
            Assert.That(library.Database.Read(c => c.Scalar<int>("SELECT count(*) FROM outbound_log")), Is.Zero);

            Click(FindButton(window, "Действия · Test channel")!);
            Assert.That(await WaitFor(() => FindRow(host.Current, "Убрать из списка") is not null), Is.True);
            Click(FindRow(host.Current, "Убрать из списка")!);
            Assert.That(await WaitFor(() => messages.Current?.Operation is not null), Is.True);
            Assert.That(await service.ArtistsAsync("youtube_music"), Is.Empty);
            Assert.That(model.Rows, Is.Empty, $"Reported {model.Source}, {model.Loading}, {model.Message}");
            Assert.That(await WaitFor(() => TextPresent(window, "Пока пусто")), Is.True,
                string.Join("\n", log.Entries.Select(entry => entry.Message)));
            Assert.That(messages.Current!.Text, Is.EqualTo("Убрано"));
            messages.Activate(messages.Current);
            Assert.That(await WaitFor(() => !model.Loading && model.Rows.Count == 1
                && TextPresent(window, "Test channel")), Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task FollowWhenAvailableDisclosesFirstAndAsksAboutAnInexactSingleResult()
    {
        await using var library = await HistoryLibrary.Create();
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Network.Json(FakeWeb.Path("/ws/2/artist"), """
            {"artists":[{"id":"11111111-1111-4111-8111-111111111111","name":"Foo Fighters","score":81}]}
            """);
        var service = Service(library);
        var plan = await service.PlanAsync(Export(artists: [new("Foo", null)]));
        await service.ApplyAsync(plan, Select(plan));
        var follows = new TransferredArtistFollow(rig.Metadata.Client, library.Writer);
        var model = new TransferredArtistsViewModel(service, new TestLog().For<TransferredArtistsViewModel>(), follows);
        var host = new SheetHost { Page = new TransferredArtistsView(model, new(), new Navigator()) };
        var window = DesignTestApp.Show(host);
        try
        {
            Assert.That(await WaitFor(() => FindButton(window, "Подписаться") is not null), Is.True);
            Assert.That(rig.Metadata.Network.Requests, Is.Empty);
            Click(FindButton(window, "Подписаться")!);
            Assert.That(await WaitFor(() => FindButton(host.Current, "Только в радаре") is not null), Is.True);
            Assert.That(TextPresent(host.Current, "Что приложение отправит"), Is.True);
            Assert.That(rig.Metadata.Network.Requests, Is.Empty);

            Click(FindButton(host.Current, "Только в радаре")!);
            Assert.That(await WaitFor(() => FindRow(host.Current, "Foo Fighters") is not null), Is.True);
            Assert.That(library.Database.Read(c => c.Scalar<int>("SELECT count(*) FROM artist WHERE followed=1")), Is.Zero);
            Click(FindRow(host.Current, "Foo Fighters")!);
            Assert.That(await WaitFor(() => FindButton(window, "Вы подписаны") is not null), Is.True);
            Assert.That(FindButton(window, "Вы подписаны")!.IsEnabled, Is.False);
            Assert.That((await rig.Metadata.Journal.ReadAsync()).Single().Operation, Is.EqualTo(OutboundOperation.ArtistCatalog));
        }
        finally
        {
            window.Close();
        }
    }

    private static bool TextPresent(Visual? root, string text) =>
        root?.GetVisualDescendants().OfType<TextBlock>().Any(label => label.IsEffectivelyVisible && label.Text == text) == true;

    private static Button? FindButton(Visual? root, string name) =>
        root?.GetVisualDescendants().OfType<Button>().FirstOrDefault(button => button.IsEffectivelyVisible &&
            AutomationProperties.GetName(button) == name);

    private static Button? FindRow(Visual? root, string label) =>
        root?.GetVisualDescendants().OfType<SettingsRow>().Select(row => row.FocusTarget).OfType<Button>().FirstOrDefault(button =>
            button.IsEffectivelyVisible && AutomationProperties.GetName(button)?.StartsWith(label, StringComparison.Ordinal) == true);

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static async Task<bool> WaitFor(Func<bool> ready)
    {
        for (var i = 0; i < 100; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (ready())
                return true;
            await Task.Delay(20);
        }
        return ready();
    }

    [AvaloniaTest]
    public void RemovalSheetShowsBothEffectsAndRequiresConfirmation()
    {
        var confirmed = false;
        var sheet = AccountTransferView.RemovalSheet(new(1, 40, 2, 1, 3, 5, 6, 4, 5), () => confirmed = true, () => { });
        var host = new SheetHost { Page = new Panel() };
        var window = DesignTestApp.Show(host);
        try
        {
            host.Show(sheet);
            var text = sheet.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text).ToArray();
            Assert.That(text.Any(value => value?.Contains("40 строк") == true), Is.True);
            Assert.That(text.Any(value => value?.Contains("2 плейлиста с другими строками") == true), Is.True);
            Assert.That(confirmed, Is.False);
            ShellHarness.Find<Button>(window, "TransferConfirmRemove")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.That(confirmed, Is.True);
        }
        finally
        {
            window.Close();
        }
    }
}
