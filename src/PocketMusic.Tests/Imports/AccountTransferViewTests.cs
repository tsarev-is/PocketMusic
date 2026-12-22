using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless.NUnit;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Home;
using PocketMusic.Imports;
using PocketMusic.Shell;
using PocketMusic.Tests.Discography;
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
            var channel = window.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Label == "Channel");
            Assert.That(channel.Description, Is.EqualTo("канал YouTube"));
            Assert.That(channel.IsOn, Is.False);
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
    public async Task ASharedArchiveThatWentWithItsWindowLeavesAPageThatOffersAnother()
    {
        await using var library = await HistoryLibrary.Create();
        var path = Zip(library, "shared.zip", ("YourLibrary.json", Fixture("spotify-albums.json")));
        var target = new AccountTransferRef(File: new("shared.zip", path), SharedChoice: true);
        var model = Model(Service(library));
        model.Initialize(target);
        var page = new AccountTransferView(model, target, new Navigator());
        var first = new SheetHost { Page = page };
        var window = DesignTestApp.Show(first);
        first.Page = null;
        window.Close();

        var next = DesignTestApp.Show(new SheetHost { Page = page });
        try
        {
            Assert.That(model.Choice, Is.Null);
            Assert.That(FindRow(next, AccountTransferTexts.Spotify), Is.Not.Null);
        }
        finally
        {
            next.Close();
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
    public async Task TheButtonOfTheEmptyListIsInReachAtTheLargestFont()
    {
        await using var library = await HistoryLibrary.Create();
        var model = new TransferredArtistsViewModel(Service(library), new ArtistFollows(library.Writer, TimeProvider.System), new TestLog().For<TransferredArtistsViewModel>());
        using var messages = new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout());
        var window = DesignTestApp.Show(new SheetHost { Page = new TransferredArtistsView(model, new Navigator(), messages) }, font: new DesignControlTests.Font(2));
        window.Height = 320;
        try
        {
            Assert.That(await WaitFor(() => TextPresent(window, "Пока пусто")), Is.True);
            DesignTestApp.AssertReachable(window, FindButton(window, AccountTransferTexts.Transfer)!);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task EmptyListLeadsToTransferAndRemovedChannelSupportsUndo()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var log = new TestLog();
        var model = new TransferredArtistsViewModel(service, new ArtistFollows(library.Writer, TimeProvider.System), log.For<TransferredArtistsViewModel>());
        using var messages = new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout());
        var navigator = new Navigator();
        var host = new SheetHost { Page = new TransferredArtistsView(model, navigator, messages) };
        var window = DesignTestApp.Show(host);
        try
        {
            Assert.That(await WaitFor(() => TextPresent(window, "Пока пусто")), Is.True);
            FindButton(window, AccountTransferTexts.Transfer)!.Command!.Execute(null);
            Assert.That(navigator.Opened, Is.EqualTo(new AccountTransferRef()));
            var plan = await service.PlanAsync(Export(artists: [new("Test channel", "UCsample")], kind: ExportArchiveKind.Takeout));
            await service.ApplyAsync(plan, Select(plan, removed: true));
            await model.LoadAsync();
            Assert.That(await WaitFor(() => TextPresent(window, "Test channel")), Is.True);
            AssertRowPeers(window);
            Assert.That(TextPresent(window, "YouTube Music · канал YouTube"), Is.True);
            Assert.That(library.Network.Creations, Is.Zero);
            Assert.That(library.Database.Read(c => c.Scalar<int>("SELECT count(*) FROM outbound_log")), Is.Zero);

            Click(FindButton(window, "Действия · Test channel")!);
            Assert.That(await WaitFor(() => FindRow(host.Current, "Убрать из списка") is not null), Is.True);
            Click(FindRow(host.Current, "Убрать из списка")!);
            Assert.That(await WaitFor(() => messages.Current?.Operation is not null), Is.True);
            Assert.That(await service.ArtistsAsync(), Is.Empty);
            Assert.That(model.Rows, Is.Empty);
            Assert.That((await service.PlanAsync(plan.Export)).Items, Is.Empty);
            Assert.That(messages.Current!.ActionLabel, Is.EqualTo("Отменить"));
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
    public async Task ResultOpensTheListWithTheNumberOfTransferredArtists()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var model = Model(service);
        var navigator = new Navigator();
        var window = DesignTestApp.Show(new AccountTransferView(model, new(), navigator));
        try
        {
            var artists = Enumerable.Range(1, 170).Select(i => new ExportArtist($"Band {i}", null)).ToArray();
            model.ShowPlan(await service.PlanAsync(Export(artists: artists)));
            await model.ApplyAsync();
            Click(FindRow(window, "Исполнители (170)")!);
            Assert.That(navigator.Opened, Is.EqualTo(new TransferredArtistsRef()));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task FollowRequiresDisclosureAndTheSharedSameNameChoiceAndKeepsExistingSettings()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        CatalogTests.ArtistFixtures(rig);
        var library = rig.Work.Library;
        var service = new AccountTransferService(library.Database, library.Writer, rig.Wishlist,
            new IdleImportNetworkFactory(), library.Log.For<AccountTransferService>());
        var follows = new ArtistFollows(library.Writer, library.Time, rig.Metadata.Client);
        var automatic = await follows.FollowAsync(new FollowTarget("Existing"), FollowMode.AutoDownload);
        var plan = await service.PlanAsync(Export(artists: [new("Nirvana", "spotify:artist:privateSynthetic"), new("Existing", null)]));
        await service.ApplyAsync(plan, Select(plan));
        using var messages = new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout());
        using var services = rig.Services().AddSingleton(follows).AddSingleton(messages).BuildServiceProvider();
        var original = App.Services;
        App.Services = services;
        var model = new TransferredArtistsViewModel(service, follows, library.Log.For<TransferredArtistsViewModel>());
        var host = new SheetHost { Page = new TransferredArtistsView(model, new Navigator(), messages) };
        var window = DesignTestApp.Show(host);
        try
        {
            Assert.That(await WaitFor(() => FindButton(window, "Подписаться") is not null), Is.True);
            Assert.That(FindButton(window, "Вы подписаны"), Is.Not.Null);
            Assert.That(TextPresent(window, "Spotify · нет в коллекции"), Is.True);
            Assert.That(follows.Current.Single(), Is.EqualTo(automatic));
            Assert.That(await rig.Metadata.Journal.ReadAsync(), Is.Empty);
            Click(FindButton(window, "Подписаться")!);
            Assert.That(await WaitFor(() => FindButton(host.Current, "Только в радаре") is not null), Is.True);
            Assert.That(TextPresent(host.Current, "Что приложение отправит"), Is.True);
            Assert.That(TextPresent(host.Current, AccountTransferTexts.FollowDisclosure), Is.True);
            Assert.That(AccountTransferTexts.FollowDisclosure, Does.Contain("до пяти исполнителей по их MBID")
                .And.Contain("Cover Art Archive").And.Contain("идентификаторам групп релизов").And.Contain("Без MBID проверка ждёт"));
            host.TryCloseTop();
            Assert.That(await service.HasFollowDisclosureAsync(), Is.False);
            Assert.That(rig.Metadata.Network.Requests, Is.Empty);

            Click(FindButton(window, "Подписаться")!);
            Assert.That(await WaitFor(() => FindButton(host.Current, "Только в радаре") is not null), Is.True);
            Click(FindButton(host.Current, "Только в радаре")!);
            Assert.That(await WaitFor(() => host.Current?.Name == "DiscographyArtistChoice"), Is.True);
            Assert.That(follows.Current.Single(), Is.EqualTo(automatic));
            Click(host.Current!.GetVisualDescendants().OfType<ItemSurface>()
                .Single(b => AutomationProperties.GetName(b)?.Contains("США", StringComparison.Ordinal) == true));
            Assert.That(await WaitFor(() => messages.Current?.Text == "Вы подписаны на Nirvana"), Is.True);
            Assert.That(await WaitFor(() => FindButton(window, "Подписаться") is null && !model.Loading), Is.True);
            Assert.That(window.GetVisualDescendants().OfType<Button>().Count(b => AutomationProperties.GetName(b) == "Вы подписаны"), Is.EqualTo(2));
            var selected = follows.Current.Single(a => a.Id != automatic.Id);
            Assert.That(selected.Mbid, Is.EqualTo(CatalogTests.Nirvana));
            Assert.That(selected.SourceId, Is.Null);
            Assert.That(selected.Mode, Is.EqualTo(FollowMode.RadarOnly));
            Assert.That(follows.Find(automatic.Id), Is.EqualTo(automatic));
            Assert.That((await follows.ReadAsync(automatic.Id))?.Mode, Is.EqualTo(FollowMode.AutoDownload));
            Assert.That(await service.HasFollowDisclosureAsync(), Is.True);
            Assert.That(model.Rows.Single(r => r.Name == "Nirvana").Target.LocalId, Is.EqualTo(selected.Id));
            Assert.That(rig.Metadata.Network.Requests.All(r => !r.Uri.ToString().Contains("privateSynthetic", StringComparison.Ordinal)), Is.True);
            Assert.That((await rig.Metadata.Journal.ReadAsync()).Select(e => e.Operation), Does.Contain(OutboundOperation.ArtistCatalog));

            await follows.UnfollowAsync(selected.Id);
            Assert.That(await WaitFor(() => FindButton(window, "Подписаться") is not null), Is.True);
            var requests = rig.Metadata.Network.Requests.Count;
            Click(FindButton(window, "Подписаться")!);
            Assert.That(await WaitFor(() => follows.Find(selected.Id) is not null && FindButton(window, "Подписаться") is null), Is.True);
            Assert.That(host.Current, Is.Null);
            Assert.That(rig.Metadata.Network.Requests, Has.Count.EqualTo(requests));
        }
        finally
        {
            window.Close();
            App.Services = original;
        }
    }

    [AvaloniaTest]
    public async Task BusyButtonsAreIndependentAndFailedFollowAndChoiceWritesReportAnError()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        CatalogTests.ArtistFixtures(rig);
        var library = rig.Work.Library;
        await library.Writer.ExecuteAsync(c =>
        {
            HistoryLibrary.Seed(c, 1, "Known", "Track");
            c.Execute("""
                UPDATE artist SET mbid='known-mbid' WHERE id=1;
                INSERT INTO app_setting(key,value,updated_at) VALUES('account_transfer_follow_disclosure','true',1);
                CREATE TRIGGER reject_follow BEFORE UPDATE OF followed ON artist
                BEGIN SELECT raise(ABORT,'follow write failed'); END;
                CREATE TRIGGER reject_choice BEFORE INSERT ON discography_preference
                BEGIN SELECT raise(ABORT,'choice write failed'); END;
                """);
        });
        var service = new AccountTransferService(library.Database, library.Writer, rig.Wishlist,
            new IdleImportNetworkFactory(), library.Log.For<AccountTransferService>());
        var plan = await service.PlanAsync(Export(artists: [new("Known", null), new("Nirvana", null)]));
        await service.ApplyAsync(plan, Select(plan));
        var follows = new ArtistFollows(library.Writer, library.Time, rig.Metadata.Client);
        using var messages = new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout());
        using var services = rig.Services().AddSingleton(follows).AddSingleton(messages).BuildServiceProvider();
        var original = App.Services;
        App.Services = services;
        var log = new TestLog();
        var model = new TransferredArtistsViewModel(service, follows, log.For<TransferredArtistsViewModel>());
        var host = new SheetHost { Page = new TransferredArtistsView(model, new Navigator(), messages) };
        var window = DesignTestApp.Show(host);
        try
        {
            Assert.That(await WaitFor(() => TextPresent(window, "Nirvana")), Is.True);
            Button Follow(string name) => FindButton(FindButton(window, "Действия · " + name)!.FindAncestorOfType<ItemRow>(), "Подписаться")!;
            var known = Follow("Known");
            var ambiguous = Follow("Nirvana");
            Click(ambiguous);
            Assert.That(ambiguous.IsEnabled, Is.False);
            Assert.That(known.IsEnabled, Is.True);
            Click(known);
            Assert.That(known.IsEnabled, Is.False);
            Assert.That(await WaitFor(() => known.IsEnabled && model.Message == "Не удалось подписаться"), Is.True);
            Assert.That(await WaitFor(() => host.Current?.Name == "DiscographyArtistChoice"), Is.True);
            Assert.That(ambiguous.IsEnabled, Is.False);
            host.TryCloseTop();
            Assert.That(await WaitFor(() => ambiguous.IsEnabled), Is.True);
            Assert.That(follows.Current, Is.Empty);

            Click(ambiguous);
            Assert.That(model.Message, Is.Empty);
            Assert.That(await WaitFor(() => host.Current?.Name == "DiscographyArtistChoice"), Is.True);
            Click(host.Current!.GetVisualDescendants().OfType<ItemSurface>()
                .Single(b => AutomationProperties.GetName(b)?.Contains("США", StringComparison.Ordinal) == true));
            Assert.That(await WaitFor(() => ambiguous.IsEnabled && TextPresent(window, "Не удалось подписаться")), Is.True);
            Assert.That(log.Entries.Count(entry => entry.Message == "Could not follow the transferred artist."), Is.EqualTo(2));
            Assert.That(follows.Current, Is.Empty);
            Assert.That(messages.Current, Is.Null);
        }
        finally
        {
            window.Close();
            App.Services = original;
        }
    }

    [AvaloniaTest]
    public async Task ReloadAndUndoKeepUnchangedRowsAndAnOpenMenuRemovesTheUpdatedRow()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var plan = await service.PlanAsync(Export(artists: [new("Alpha", null), new("Beta", null)]));
        await service.ApplyAsync(plan, Select(plan));
        var follows = new ArtistFollows(library.Writer, TimeProvider.System);
        var model = new TransferredArtistsViewModel(service, follows, new TestLog().For<TransferredArtistsViewModel>());
        using var messages = new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout());
        var host = new SheetHost { Page = new TransferredArtistsView(model, new Navigator(), messages) };
        var window = DesignTestApp.Show(host);
        try
        {
            Assert.That(await WaitFor(() => TextPresent(window, "Beta")), Is.True);
            var rows = model.Rows;
            var alpha = FindButton(window, "Действия · Alpha")!;
            alpha.Focus();
            var reload = model.LoadAsync();
            Assert.That(model.Loading, Is.False);
            Assert.That(alpha.IsEffectivelyVisible, Is.True);
            await reload;
            Assert.That(model.Rows, Is.SameAs(rows));
            Assert.That(FindButton(window, "Действия · Alpha"), Is.SameAs(alpha));
            Assert.That(alpha.IsFocused, Is.True);

            var previous = rows[1];
            Click(FindButton(window, "Действия · Beta")!);
            Assert.That(await WaitFor(() => FindRow(host.Current, "Убрать из списка") is not null), Is.True);
            var followed = await follows.FollowAsync(previous.Target);
            await model.RecordFollowAsync(previous, followed);
            Assert.That(rows[1].Target.LocalId, Is.EqualTo(followed.Id));
            Assert.That(rows[1], Is.Not.EqualTo(previous));
            await follows.ChooseArtistAsync(followed.Id, CatalogTests.Nirvana);
            await model.RecordFollowAsync(previous, follows.Find(followed.Id)!);
            Assert.That(rows[1].Target.Mbid, Is.EqualTo(CatalogTests.Nirvana));
            Click(FindRow(host.Current, "Убрать из списка")!);
            Assert.That(await WaitFor(() => messages.Current?.Operation is not null), Is.True);
            Assert.That(rows.Select(r => r.Name), Is.EqualTo(new[] { "Alpha" }));
            messages.Activate(messages.Current!);
            Assert.That(await WaitFor(() => rows.Count == 2 && TextPresent(window, "Beta")), Is.True);
            Assert.That(FindButton(window, "Действия · Alpha"), Is.SameAs(alpha));
            Assert.That(rows[1].Target.LocalId, Is.EqualTo(followed.Id));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AnAnswerKeepsTheOpenListAndItsLength()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var model = Model(service);
        var window = DesignTestApp.Show(new AccountTransferView(model, new("spotify"), new Navigator()));
        try
        {
            var plan = await service.PlanAsync(Export(saved: Enumerable.Range(1, 60).Select(i => Track("Song " + i)).ToArray()));
            model.ShowPlan(plan);
            Dispatcher.UIThread.RunJobs();
            Click(FindRow(window, "Сохранённые треки")!);
            Click(ShellHarness.Find<Button>(window, "TransferMore")!);
            Assert.That(FindRow(window, "Song 60"), Is.Not.Null);

            model.AnswerTrack(plan.Items.First(item => item.Match is not null).Match!, true);
            Dispatcher.UIThread.RunJobs();
            Assert.That(FindRow(window, "Song 60"), Is.Not.Null);

            model.ShowPlan(await service.PlanAsync(plan.Export));
            Dispatcher.UIThread.RunJobs();
            Assert.That(FindRow(window, "Song 1"), Is.Null, "Another plan starts with closed lists.");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task AnAnswerKeepsAClosedShortListClosed_AndThePlanIsLetGo()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var model = Model(service);
        var view = new AccountTransferView(model, new("spotify"), new Navigator());
        var window = DesignTestApp.Show(view);
        try
        {
            var plan = await service.PlanAsync(Export(saved: Enumerable.Range(1, 3).Select(i => Track("Song " + i)).ToArray()));
            model.ShowPlan(plan);
            Dispatcher.UIThread.RunJobs();
            Assert.That(FindRow(window, "Song 1"), Is.Not.Null, "A short list starts open.");
            Click(FindRow(window, "Сохранённые треки")!);

            model.AnswerTrack(plan.Items.First(item => item.Match is not null).Match!, true);
            Dispatcher.UIThread.RunJobs();
            Assert.That(FindRow(window, "Song 1"), Is.Null);

            model.Reset();
            Dispatcher.UIThread.RunJobs();
            Assert.That(view.ShownPlan, Is.Null, "The page does not keep a plan nobody looks at.");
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

    [AvaloniaTest]
    public async Task VkShareSkipsModeChoiceAndReportCopyIsLocal()
    {
        await using var library = await HistoryLibrary.Create();
        using var messages = new SnackbarQueue(TimeProvider.System, new DesignBehaviorTests.Timeout());
        var path = Zip(library, "shared.zip", ("index.html", ""), ("audio/audio0.htm", "<p>Кино - Группа крови</p><p>broken</p>"),
            ("audio/mystery.html", "<h1>Unknown</h1>"));
        var model = Model(Service(library));
        var target = (AccountTransferRef)AccountTransferPages.SharedExport(ExportArchive.Recognize(path), new("vk.zip", path, true));
        Assert.That(target.SharedChoice, Is.False);
        model.Initialize(target);
        var host = new SheetHost { Page = new AccountTransferView(model, target, new Navigator(), messages) };
        var window = DesignTestApp.Show(host);
        try
        {
            Assert.That(await WaitFor(() => model.Phase == AccountTransferPhase.Preview), Is.True);
            Assert.That(host.Current, Is.Null);
            Assert.That(File.Exists(path), Is.False);
            Assert.That(model.Hearts && model.Wishlist, Is.True);
            Assert.That(TextPresent(window, AccountTransferTexts.VkGaps), Is.True);
            Assert.That(FindRow(window, "Мои аудиозаписи"), Is.Not.Null);
            Assert.That(ShellHarness.Find<TextBlock>(window, "TransferSummary")!.Text, Does.StartWith("Плейлистов в архиве нет"));
            var skipped = FindRow(window, "Пропущено: 1 страница, 1 строка")!;
            Assert.That(skipped, Is.TypeOf<ItemSurface>());
            Click(skipped);
            Assert.That(host.Current!.GetVisualDescendants().OfType<TextBlock>().Any(label =>
                label.Text?.Contains("audio0.htm · не удалось разобрать строку") == true), Is.True);
            Click(FindButton(host.Current, AccountTransferTexts.Structure)!);
            Assert.That(TextPresent(host.Current, model.Report!.Structure), Is.True);
            var copy = FindButton(host.Current, "Скопировать")!;
            Assert.That(copy.Focusable, Is.True);
            Click(copy);
            Assert.That(await WaitFor(() => messages.Current?.Text == "Скопировано"), Is.True);
            Assert.That(await window.Clipboard!.TryGetTextAsync(), Is.EqualTo(model.Report.Structure).And.Not.Contain("Кино"));
            Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT count(*) FROM outbound_log")), Is.Zero);
            host.TryCloseTop();
            await model.ApplyAsync();
            Assert.That(TextPresent(window, "Другие разделы архива не открывались"), Is.True);
            Assert.That(FindRow(window, "Пропущено: 1 страница, 1 строка"), Is.Not.Null);
            Assert.That(FindButton(window, "Найти и скачать недостающее (1)"), Is.Not.Null);
            model.Reset();
            await model.LoadPastAsync();
            var past = FindRow(window, "VK · ")!;
            Assert.That(AutomationProperties.GetName(past), Does.Contain("Пропущено: 1 страница, 1 строка"));
            Click(past);
            Assert.That(await WaitFor(() => FindButton(host.Current, "Удалить") != null), Is.True);
            Assert.That(await library.Wishlist.ListAsync(), Has.Count.EqualTo(1));
            Click(FindButton(host.Current, "Удалить")!);
            Assert.That(await WaitFor(() => model.Past.Count == 0), Is.True);
            Assert.That(await library.Wishlist.ListAsync(), Is.Empty);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task VkSettingsHelpErrorsAndDisabledSelections()
    {
        await using var library = await HistoryLibrary.Create();
        var service = Service(library);
        var model = Model(service);
        var navigator = new Navigator();
        var window = DesignTestApp.Show(new AccountTransferView(model, new(), navigator));
        try
        {
            Click(FindRow(window, AccountTransferTexts.Vk)!);
            var target = (AccountTransferRef)navigator.Opened!;
            Assert.That(target.Source, Is.EqualTo("vk"));
            model = Model(service);
            model.Initialize(target);
            window.Content = new AccountTransferView(model, target, navigator);
            Assert.That(await WaitFor(() => TextPresent(window, AccountTransferTexts.VkHelp)), Is.True);
            var spotify = Zip(library, "other.zip", ("YourLibrary.json", Fixture("spotify-albums.json")));
            await model.ReadAsync(new("other.zip", spotify));
            Assert.That(model.Message, Is.EqualTo("Это выгрузка Spotify"));
            Assert.That(FindButton(window, "Перенести из Spotify"), Is.Not.Null);
            await model.SwitchSourceAsync();
            Assert.That(model.Source, Is.EqualTo("spotify"));
            model.Cancel();
            model.Initialize(target);
            var changed = Zip(library, "changed.zip", ("index.html", ""), ("music/audio.htm", "<p>???</p>"));
            await model.ReadAsync(new("changed.zip", changed, true));
            Assert.That(File.Exists(changed), Is.False);
            Assert.That(FindButton(window, AccountTransferTexts.Structure), Is.Not.Null);
            Assert.That(ShellHarness.Find<Button>(window, "TransferApply"), Is.Null);
            var path = Zip(library, "vk.zip", ("index.html", ""), ("music/audio.htm", "<p>Band - Track</p>"));
            var read = model.ReadAsync(new("vk.zip", path));
            Assert.That(ShellHarness.Find<ProgressBar>(window, "TransferProgress"), Is.Not.Null);
            await read;
            Assert.That(FindRow(window, "Пропущено"), Is.Null);
            Click(FindRow(window, "Track")!);
            Assert.That(ShellHarness.Find<Button>(window, "TransferApply")!.IsEnabled, Is.False);
            Assert.That(TextPresent(window, AccountTransferTexts.SelectItems), Is.True);
            Click(FindButton(window, "Отмена")!);
            Assert.That(model.Phase, Is.EqualTo(AccountTransferPhase.Intro));
            Assert.That(await service.PastAsync(), Is.Empty);
            Assert.That(File.Exists(path), Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task VkCancellationAndRestartDeleteOnlyPrivateCopiesAndHistoryOffersTransfer()
    {
        await using var library = await HistoryLibrary.Create();
        var dirs = new AppDirectories(library.Root, library.Root, library.Root);
        var cache = new HistoryExportCache(dirs, new LocalFileSystem());
        var path = Zip(library, "vk.zip", ("index.html", ""), ("music/audio.htm", "<p>Band - Track</p>"));
        using var input = File.OpenRead(path);
        var copy = await cache.CopyAsync(input, "shared", shared: true);
        input.Position = 0;
        var abandoned = await cache.CopyAsync(input, "vk.zip", shared: false);
        var model = Model(Service(library));
        model.Initialize(new("vk"));
        var window = DesignTestApp.Show(new AccountTransferView(model, new("vk"), new Navigator()));
        try
        {
            var reading = model.ReadAsync(new("vk.zip", copy!, true));
            Click(FindButton(window, "Отменить")!);
            await reading;
            Assert.That(model.Phase, Is.EqualTo(AccountTransferPhase.Intro));
            Assert.That(File.Exists(copy), Is.False);
            Assert.That(File.Exists(abandoned), Is.True);
            new HistoryExportCache(dirs, new LocalFileSystem()).ClearPreviousCopies();
            Assert.That(File.Exists(abandoned), Is.False);
            Assert.That(File.Exists(path), Is.True);
            var history = new HistoryImportViewModel(library.Service);
            var opened = false;
            window.Content = new HistoryImportView(history, () => opened = true);
            await history.OpenFileAsync(path);
            Assert.That(await WaitFor(() => history.Message == "В архиве VK нет истории прослушиваний"), Is.True);
            Click(FindRow(window, AccountTransferTexts.Transfer)!);
            Assert.That(opened, Is.True);
            Assert.That(library.Database.Read(c => c.Scalar<int>("SELECT count(*) FROM transfer_batch")), Is.Zero);
            Assert.That(library.Database.Read(c => c.Scalar<int>("SELECT count(*) FROM history_import")), Is.Zero);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task VkRepeatQuestionsRemovedGroupsAndInterruption()
    {
        await using var library = await HistoryLibrary.Create();
        await library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO transfer_batch(batch_key,source,file_hash,created_at,state) VALUES('abandoned','vk','synthetic',1,'started')
            """));
        var service = Service(library);
        var model = Model(service);
        var window = DesignTestApp.Show(new AccountTransferView(model, new("vk"), new Navigator()));
        try
        {
            await model.LoadPastAsync();
            Assert.That(FindRow(window, AccountTransferTexts.Interrupted), Is.Not.Null);
            model.DismissInterrupted();
            var export = await VkArchiveTests.Parse(("music/playlist.htm", "<h1>Дорога</h1><p>One - Two</p>"));
            model.ShowPlan(await service.PlanAsync(export));
            await model.ApplyAsync();
            var batch = model.Result!.Batch;
            model.ShowPlan(await service.PlanAsync(export));
            Assert.That(TextPresent(window, "Нового нет"), Is.True);
            Assert.That(ShellHarness.Find<Button>(window, "TransferApply"), Is.Null);
            var changed = await VkArchiveTests.Parse(("music/playlist.htm", "<h1>Дорога</h1><p>One - Two</p><p>Three - Four</p>"));
            model.ShowPlan(await service.PlanAsync(changed));
            Assert.That(FindRow(window, "Это тот же плейлист «Дорога»?"), Is.Not.Null);
            Assert.That(ShellHarness.Find<Button>(window, "TransferApply")!.IsEnabled, Is.False);
            Assert.That(TextPresent(window, "Ответьте на вопросы о плейлистах (1)"), Is.True);
            await service.RemoveAsync(batch);
            model.ShowPlan(await service.PlanAsync(export));
            Assert.That(FindRow(window, AccountTransferTexts.PreviouslyRemoved), Is.Not.Null);
            Assert.That(model.CanApply, Is.False);
        }
        finally
        {
            window.Close();
        }
    }
}
