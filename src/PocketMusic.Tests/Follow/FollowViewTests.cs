using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Acquisition.Follow;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Search.Online;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Discography;
using PocketMusic.Downloads;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Search;
using PocketMusic.Tests.Shell;
using PocketMusic.ViewModels;
using static PocketMusic.Tests.Discography.DiscographyDownloadsTests;
using static PocketMusic.Tests.Discography.EditionAndCandidateTests;

namespace PocketMusic.Tests.Follow;

/// <summary>
/// The subscriptions on the screens: the button of a network artist page, «Подписки», the mark of a new release and the offer after a
/// discography.
/// </summary>
public sealed class FollowViewTests
{
    private sealed class Screen : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly IServiceProvider? _original = App.Services;

        internal Screen(DiscographyRig rig, double height = 800, double fontScale = 1)
        {
            var library = rig.Work.Library;
            Follows = new ArtistFollows(library.Writer, library.Time, rig.Metadata.Client);
            DownloadsViewModel? downloadModel = null;
            Shell = ShellHarness.Create(height: height, fontScale: fontScale, configureRoots: (h, roots) =>
            {
                downloadModel = new DownloadsViewModel(rig.Work.Coordinator, h.Navigator, h.Settings, library.Storage,
                    announcer: h.Announcer, time: library.Time, wishlist: new WishlistSink(rig.Wishlist, library.Time),
                    wishlistStore: rig.Wishlist, wishlistDownloads: rig.WishlistDownloads, follows: Follows);
                h.AddDownloads(downloadModel);
                // The library root of the app is a library screen; its model is enough to see the section «Исполнители» asked for.
                roots.Register(TabId.Library, () => new ShellPage(new PocketMusic.Library.LibraryScreenModel(null!), _ => new Border()));
            });
            DownloadModel = downloadModel!;
            var services = rig.Services().AddSingleton(Shell.Shell).AddSingleton(Shell.Snackbars)
                .AddSingleton<INavigator>(Shell.Navigator).AddSingleton(DownloadModel).AddSingleton<ISearchHost>(new TestSearchHost(Shell))
                .AddSingleton<Core.Playback.IPlaybackService>(Shell.Playback).AddSingleton<Core.Platform.INetworkStatus>(rig.Work.Network)
                .AddSingleton<AlbumTotals>().AddSingleton(Follows).AddSingleton(rig.Metadata.Services)
                .AddSingleton<TimeProvider>(library.Time);
            _provider = services.BuildServiceProvider();
            App.Services = _provider;
            NetworkPages.Register(Shell.Navigator.Pages, _provider);
        }

        internal ShellHarness Shell { get; }
        internal ArtistFollows Follows { get; }
        internal DownloadsViewModel DownloadModel { get; }

        internal BottomSheet? Sheet => Shell.View.GetVisualDescendants().OfType<BottomSheet>()
            .LastOrDefault(s => s.IsEffectivelyVisible && s.IsEffectivelyEnabled);

        internal List<T> Controls<T>() where T : Control => Shell.View.GetVisualDescendants().OfType<T>()
            .Where(c => c.IsEffectivelyVisible && c.IsEffectivelyEnabled).ToList();

        internal T? Named<T>(string name) where T : Control => Controls<T>().FirstOrDefault(c => ShellHarness.IsNamed(c, name));

        internal bool HasText(string text) => Controls<TextBlock>().Any(t => t.Text == text);

        internal Button FollowButton => Named<Button>("ArtistFollowButton") ?? throw new AssertionException("No follow button");

        internal void ClickInSheet(string text) => Shell.Click(Sheet!.GetVisualDescendants().OfType<Button>()
            .First(b => b.IsEffectivelyVisible && (b.Content as string == text || AutomationProperties.GetName(b) == text)));

        internal void WaitFor(Func<bool> condition)
        {
            ShellHarness.PumpUntil(() =>
            {
                Shell.Pump();
                return condition();
            });
            Assert.That(condition(), Is.True);
        }

        public async ValueTask DisposeAsync()
        {
            App.Services = _original;
            await Shell.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }

    [AvaloniaTest]
    public async Task NetworkArtistPageFollowsWithTheChosenArtistOfMusicBrainzAndRemembersItsReleases()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        FollowAnswers.ReleaseGroups(rig.Metadata.Network, [FollowAnswers.OkComputer], CatalogTests.Nirvana);
        var artist = new DiscographyArtist("Radiohead", NetworkId: "UCtest");
        await rig.Store.SaveOptionsAsync(artist, new(CatalogTests.Nirvana));
        await using var view = new Screen(rig);

        view.Shell.Navigator.Open(new NetworkArtistRef(artist.NetworkId!, artist.Name));
        view.WaitFor(() => view.Named<Button>("DiscographyRelease." + FollowAnswers.OkComputer.Id) is not null);
        Assert.That(view.FollowButton.Content, Is.EqualTo("Подписаться"));
        view.Shell.Click(view.FollowButton);

        view.WaitFor(() => view.Shell.Snackbars.Current?.Text == "Вы подписаны на Radiohead");
        view.WaitFor(() => view.FollowButton.Content as string == "Вы подписаны");
        var followed = view.Follows.Current.Single();
        var releases = await view.Follows.ReleasesAsync(followed.Id);
        Assert.Multiple(() =>
        {
            Assert.That(view.Shell.Snackbars.Current!.ActionLabel, Is.EqualTo("Настроить"));
            Assert.That(AutomationProperties.GetName(view.FollowButton), Is.EqualTo("Вы подписаны"));
            Assert.That(followed.Mbid, Is.EqualTo(CatalogTests.Nirvana));
            Assert.That(followed.SourceId, Is.EqualTo("UCtest"));
            Assert.That(followed.Mode, Is.EqualTo(FollowMode.RadarOnly));
            Assert.That(releases.Select(r => r.Key), Is.EqualTo(new[] { FollowAnswers.OkComputer.Id }));
        });

        view.Shell.Snackbars.Activate(view.Shell.Snackbars.Current!);
        view.WaitFor(() => view.Sheet?.Name == "FollowSettingsSheet");
    }

    [AvaloniaTest]
    public async Task AnAmbiguousNameAsksForTheArtistOfMusicBrainzBeforeTheSubscription()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        CatalogTests.ArtistFixtures(rig);
        await using var view = new Screen(rig);

        view.Shell.Navigator.Open(new NetworkArtistRef("UCnirvana", "Nirvana"));
        view.WaitFor(() => view.Sheet?.Name == "DiscographyArtistChoice");
        view.ClickInSheet("Назад");
        view.WaitFor(() => view.Sheet is null);

        view.Shell.Click(view.FollowButton);
        view.WaitFor(() => view.Sheet?.Name == "DiscographyArtistChoice");
        Assert.That(view.Follows.Current, Is.Empty);
        view.Shell.Click(view.Sheet!.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b)?.Contains("США", StringComparison.Ordinal) == true));

        view.WaitFor(() => view.Follows.Current.Count == 1);
        Assert.That(view.Follows.Current.Single().Mbid, Is.EqualTo(CatalogTests.Nirvana));
        view.WaitFor(() => view.FollowButton.Content as string == "Вы подписаны");
    }

    [AvaloniaTest]
    public async Task ANewReleaseOfASubscriptionIsMarkedOnTheArtistPage()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var fresh = new FollowAnswers.Group("group-fresh", "Fresh Album", "2026-02-25");
        FollowAnswers.ReleaseGroups(rig.Metadata.Network, [FollowAnswers.OkComputer, fresh], CatalogTests.Nirvana);
        var artist = new DiscographyArtist("Radiohead", NetworkId: "UCtest");
        await rig.Store.SaveOptionsAsync(artist, new(CatalogTests.Nirvana));
        await using var view = new Screen(rig);
        var followed = await view.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: CatalogTests.Nirvana));
        await NewReleaseAsync(rig, followed.Id, fresh);
        await view.Follows.LoadAsync();
        // The new release is already queued (the automatic download took it): the mark stays beside the state of the download.
        var edition = Edition(1, "edition-fresh", fresh.Title, fresh.Id);
        await rig.Downloads.StartAsync(new("Radiohead"), CatalogTests.Nirvana, [Prepare(edition, Copy(edition, "fresh-copy"))], false, true);

        view.Shell.Navigator.Open(new NetworkArtistRef(artist.NetworkId!, artist.Name));
        view.WaitFor(() => view.Named<Button>("DiscographyRelease." + fresh.Id) is not null);
        view.WaitFor(() => view.FollowButton.Content as string == "Вы подписаны");
        view.WaitFor(() => Marks(fresh.Id).Count > 1);
        Assert.Multiple(() =>
        {
            Assert.That(Marks(fresh.Id), Does.Contain("новое"));
            Assert.That(Marks(fresh.Id).Where(m => m != "новое"), Is.Not.Empty, "the state of its download is shown too");
            Assert.That(AutomationProperties.GetName(view.Named<Button>("DiscographyRelease." + fresh.Id)!), Does.Contain("новое"));
            Assert.That(Marks(FollowAnswers.OkComputer.Id), Does.Not.Contain("новое"));
        });

        // 14 days after it was found the mark goes, as soon as the subscriptions are read again.
        rig.Work.Library.Time.Advance(TimeSpan.FromDays(15));
        await view.Follows.LoadAsync();
        view.WaitFor(() => !Marks(fresh.Id).Contains("новое"));

        List<string?> Marks(string key) => view.Named<Button>("DiscographyRelease." + key)!.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text) && t.Text != fresh.Title && t.Text != FollowAnswers.OkComputer.Title
                && t.Text is not ("2026" or "1997"))
            .Select(t => t.Text).ToList();
    }

    [AvaloniaTest]
    public async Task UndoOfAnUnfollowIsAnUndoableOperationOfFiveSeconds()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var view = new Screen(rig);
        var followed = await view.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: FollowAnswers.Radiohead));
        var clock = view.Shell.Playback.Clock;

        _ = ArtistFollowUi.UnfollowAsync(followed.Id);
        view.WaitFor(() => view.Shell.Snackbars.Current?.Text == "Подписка снята");
        Assert.That(view.Shell.Snackbars.Current!.Operation, Is.Not.Null);
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.That(view.Shell.Snackbars.Current?.Text, Is.EqualTo("Подписка снята"), "still there after four seconds");
        view.Shell.Snackbars.Activate(view.Shell.Snackbars.Current!);
        view.WaitFor(() => view.Follows.Find(followed.Id) is not null);

        _ = ArtistFollowUi.UnfollowAsync(followed.Id);
        view.WaitFor(() => view.Shell.Snackbars.Current?.Text == "Подписка снята");
        clock.Advance(TimeSpan.FromSeconds(5));
        view.WaitFor(() => view.Shell.Snackbars.Current?.Text != "Подписка снята");
        Assert.That(view.Follows.Find(followed.Id), Is.Null);
    }

    [AvaloniaTest]
    public async Task ANewReleaseInSubscriptionsTellsWhatItsDownloadDoesNow()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var view = new Screen(rig);
        var followed = await view.Follows.FollowAsync(new FollowTarget("Alpha", Mbid: FollowAnswers.Radiohead));
        var downloaded = new FollowAnswers.Group("group-done", "Done Album", "2026-02-25");
        var removed = new FollowAnswers.Group("group-gone", "Gone Album", "2026-02-26");
        await NewReleaseAsync(rig, followed.Id, downloaded);
        await NewReleaseAsync(rig, followed.Id, removed);
        var edition = Edition(1, "edition-done", downloaded.Title, downloaded.Id);
        var job = (await rig.Downloads.StartAsync(new("Alpha"), FollowAnswers.Radiohead, [Prepare(edition, Copy(edition, "done-copy"))], false, true))!.Value;
        await rig.Work.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE follow_release SET auto_state='queued', job_id=@job WHERE release_key=@key", ("@job", job), ("@key", downloaded.Id));
            c.Execute("UPDATE follow_release SET auto_state='queued', job_id=987654 WHERE release_key=@key", ("@key", removed.Id));
        });

        view.Shell.Navigator.Open(new FollowedArtistsRef());
        view.WaitFor(() => view.Named<SettingsRow>("FollowRelease." + downloaded.Id) is not null);
        Assert.Multiple(() =>
        {
            Assert.That(view.Named<SettingsRow>("FollowRelease." + downloaded.Id)!.Description, Is.EqualTo("Alpha · Альбом · 2026-02-25 · Скачивается"));
            Assert.That(view.Named<SettingsRow>("FollowRelease." + removed.Id)!.Description, Is.EqualTo("Alpha · Альбом · 2026-02-26"),
                "a download that is gone tells nothing");
        });

        await rig.Work.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET state='imported', reason=NULL WHERE id=@id OR parent_id=@id",
            ("@id", job)));
        await rig.Work.Store.UpdateAsync(job, j => j);
        view.WaitFor(() => view.Named<SettingsRow>("FollowRelease." + downloaded.Id)?.Description == "Alpha · Альбом · 2026-02-25 · Скачано");
    }

    [AvaloniaTest]
    public async Task AnAmbiguousNameTappedBeforeTheDiscographyLoadedAsksForTheArtistToo()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        CatalogTests.ArtistFixtures(rig);
        await using var view = new Screen(rig);

        // The page has no discography and no section yet: the subscription finds the artist itself.
        _ = ArtistFollowUi.FollowAsync(view.Shell.View, new FollowTarget("Nirvana", Source: "YouTubeMusic", SourceId: "UCnirvana"), null, null);
        view.WaitFor(() => view.Sheet?.Name == "DiscographyArtistChoice");
        Assert.That(view.Follows.Current, Is.Empty);
        view.Shell.Click(view.Sheet!.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b)?.Contains("США", StringComparison.Ordinal) == true));

        view.WaitFor(() => view.Follows.Current.Count == 1);
        var options = rig.Store.OptionsAsync(new DiscographyArtist("Nirvana", NetworkId: "UCnirvana"));
        view.WaitFor(() => options.IsCompleted);
        Assert.Multiple(() =>
        {
            Assert.That(view.Follows.Current.Single().Mbid, Is.EqualTo(CatalogTests.Nirvana));
            Assert.That(options.Result.ArtistMbid, Is.EqualTo(CatalogTests.Nirvana), "the discography opens with the same artist");
        });
    }

    [AvaloniaTest]
    public async Task AChoiceInTheDiscographyGivesTheSubscriptionItsArtist()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        CatalogTests.ArtistFixtures(rig);
        await using var view = new Screen(rig);
        var followed = await view.Follows.FollowAsync(new FollowTarget("Nirvana", Source: "YouTubeMusic", SourceId: "UCnirvana"));
        Assert.That(followed.Mbid, Is.Null);

        view.Shell.Navigator.Open(new NetworkArtistRef("UCnirvana", "Nirvana"));
        view.WaitFor(() => view.Sheet?.Name == "DiscographyArtistChoice");
        view.Shell.Click(view.Sheet!.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetName(b)?.Contains("США", StringComparison.Ordinal) == true));

        view.WaitFor(() => view.Follows.Find(followed.Id)?.Mbid == CatalogTests.Nirvana);
    }

    [AvaloniaTest]
    public async Task SubscriptionsListTheArtistsByNameWithTheirModeAndCheckAndTheNewReleases()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var view = new Screen(rig);
        var zeta = await view.Follows.FollowAsync(new FollowTarget("Zeta"));
        var alpha = await view.Follows.FollowAsync(new FollowTarget("Alpha", Mbid: FollowAnswers.Radiohead));
        await view.Follows.SetModeAsync(alpha.Id, FollowMode.AutoDownload);
        var now = rig.Work.Library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        await rig.Work.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE artist SET follow_last_check_at=@at, follow_last_check_ok=0 WHERE id=@id", ("@id", zeta.Id), ("@at", now));
            c.Execute("UPDATE artist SET follow_last_check_at=@at, follow_last_check_ok=1, follow_last_ok_at=@at WHERE id=@id",
                ("@id", alpha.Id), ("@at", now));
        });
        await NewReleaseAsync(rig, alpha.Id, new FollowAnswers.Group("group-fresh", "Fresh Album", "2026-02-25"));
        await view.Follows.LoadAsync();

        view.Shell.Navigator.Open(new FollowedArtistsRef());
        view.WaitFor(() => view.Named<SettingsRow>("FollowedArtist." + zeta.Id) is not null);
        var clock = DateTimeOffset.FromUnixTimeMilliseconds(now).ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Multiple(() =>
        {
            Assert.That(view.HasText("Подписки (2)"), Is.True);
            Assert.That(view.HasText("Новые релизы"), Is.True);
            Assert.That(view.Named<SettingsRow>("FollowRelease.group-fresh")?.Description, Is.EqualTo("Alpha · Альбом · 2026-02-25"));
            Assert.That(view.Named<SettingsRow>("FollowedArtist." + alpha.Id)!.Description,
                Is.EqualTo("Автозагрузка · Альбомы, EP\nПроверено сегодня, " + clock));
            Assert.That(view.Named<SettingsRow>("FollowedArtist." + zeta.Id)!.Description,
                Is.EqualTo("Только в радаре · Альбомы, EP\nПоследняя проверка не удалась · сегодня, " + clock));
            Assert.That(view.Named<TextBlock>("FollowCheckOff"), Is.Null);
            Assert.That(view.Named<RowListBox>("FollowedArtists"), Is.Not.Null, "a virtualized list");
        });
        var rows = view.Controls<SettingsRow>().Select(r => r.Name).OfType<string>()
            .Where(n => n.StartsWith("FollowedArtist.", StringComparison.Ordinal)).ToList();
        Assert.That(rows, Is.EqualTo(new[] { "FollowedArtist." + alpha.Id, "FollowedArtist." + zeta.Id }));

        view.Shell.Click(view.Controls<Button>().Single(b => AutomationProperties.GetName(b) == "Действия · Zeta"));
        view.WaitFor(() => view.Sheet is not null);
        view.Shell.Click(view.Sheet!.GetVisualDescendants().OfType<SettingsRow>().Single().GetVisualDescendants().OfType<ItemSurface>().First());
        view.WaitFor(() => view.Shell.Snackbars.Current?.Text == "Подписка снята");
        view.WaitFor(() => view.HasText("Подписки (1)"));
        view.Shell.Snackbars.Activate(view.Shell.Snackbars.Current!);
        view.WaitFor(() => view.HasText("Подписки (2)"));
    }

    [AvaloniaTest]
    public async Task SubscriptionsWithoutRows_ScrollWithTheirNoticeAtTheLargestFont()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Services.SetNewReleasesEnabled(false);
        await using var view = new Screen(rig, height: 480, fontScale: 2);
        view.Shell.Navigator.Open(new FollowedArtistsRef());
        view.WaitFor(() => view.Named<EmptyState>("FollowedArtistsEmpty") is not null);

        foreach (var name in new[] { "Исполнители", "Включить" })
            DesignTestApp.AssertReachable(view.Shell.Window, view.Controls<Button>().Single(b => b.FindAncestorOfType<FollowedArtistsView>() is not null && b.Content as string == name));

        await view.Follows.FollowAsync(new FollowTarget("Zeta"), FollowMode.RadarOnly);
        view.WaitFor(() => view.Named<RowListBox>("FollowedArtists") is not null);
        view.WaitFor(() => view.Controls<ScrollViewer>().Count(s => s.FindAncestorOfType<FollowedArtistsView>() is not null
            && s.VerticalScrollBarVisibility != Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled && s.FindAncestorOfType<TextBox>() is null) == 1);
    }

    [AvaloniaTest]
    public async Task SubscriptionsSayWhenTheCheckIsOffAndSendToTheArtistsWhenEmpty()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Services.SetNewReleasesEnabled(false);
        await using var view = new Screen(rig);

        view.Shell.Navigator.Open(new FollowedArtistsRef());
        view.WaitFor(() => view.Named<EmptyState>("FollowedArtistsEmpty") is not null);
        Assert.Multiple(() =>
        {
            Assert.That(view.HasText("Проверка новинок выключена во «Внешних сервисах» раздела «О приложении»"), Is.True);
            Assert.That(view.HasText("Пока пусто"), Is.True);
        });
        view.Shell.Click(view.Controls<Button>().Single(b => b.Content as string == "Включить"));
        view.WaitFor(() => !view.HasText("Проверка новинок выключена во «Внешних сервисах» раздела «О приложении»"));
        Assert.That(rig.Metadata.Services.IsOperationEnabled(OutboundOperation.NewReleases), Is.True);

        view.Shell.Tap(view.Named<EmptyState>("FollowedArtistsEmpty")!.GetVisualDescendants().OfType<Button>()
            .Single(b => b.IsEffectivelyVisible && (b.Content as string == "Исполнители" || AutomationProperties.GetName(b) == "Исполнители")));
        view.WaitFor(() =>
        {
            view.Shell.View.FinishTransitions();
            return view.Named<EmptyState>("FollowedArtistsEmpty") is null;
        });
        var library = view.Shell.Shell.Tabs.First(t => t.Id == TabId.Library);
        Assert.Multiple(() =>
        {
            Assert.That(view.Shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Library), "«Исполнители» leads to the library, wherever the list was opened from");
            Assert.That(library.Stack.CanPop, Is.False);
            Assert.That((library.Stack.Root.ViewModel as PocketMusic.Library.LibraryScreenModel)?.RootSection, Is.EqualTo(Core.Library.Ui.Section.Artists));
        });
    }

    [AvaloniaTest]
    public async Task AFinishedDiscographyOffersTheSubscriptionWithoutTheAutomaticDownloads()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var view = new Screen(rig);
        var id = await FinishedDiscographyAsync(rig);
        await view.Follows.LoadAsync();

        view.Shell.OpenDownloads();
        await view.DownloadModel.RefreshAsync();
        view.WaitFor(() => view.Named<Button>("DownloadAction.Follow." + id) is not null);
        view.Shell.Click(view.Named<Button>("DownloadAction.Follow." + id)!);
        view.WaitFor(() => view.Sheet?.Name == "FollowOfferSheet");
        Assert.Multiple(() =>
        {
            Assert.That(view.HasText("Подписаться на исполнителя?"), Is.True);
            Assert.That(view.Sheet!.GetVisualDescendants().OfType<SettingsRow>().Single(r => r.Name == "FollowOfferAutomatic").IsOn, Is.False);
        });
        view.ClickInSheet("Подписаться");

        view.WaitFor(() => view.Follows.Current.Count == 1);
        var followed = view.Follows.Current.Single();
        Assert.Multiple(() =>
        {
            Assert.That(followed.Name, Is.EqualTo("Radiohead"));
            Assert.That(followed.Mbid, Is.EqualTo(FollowAnswers.Radiohead));
            Assert.That(followed.Mode, Is.EqualTo(FollowMode.RadarOnly));
        });
        view.WaitFor(() => view.Named<Button>("DownloadAction.Follow." + id) is null);
    }

    [AvaloniaTest]
    public async Task AFinishedDiscographyOfAFollowedArtistOffersNothing()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var view = new Screen(rig);
        await view.Follows.FollowAsync(new FollowTarget("Radiohead", Mbid: FollowAnswers.Radiohead));
        var id = await FinishedDiscographyAsync(rig);

        view.Shell.OpenDownloads();
        await view.DownloadModel.RefreshAsync();
        view.WaitFor(() => view.DownloadModel.Items.OfType<DownloadRowModel>().Any(r => r.Id == id && r.Job.State == DownloadState.Imported));
        Assert.Multiple(() =>
        {
            Assert.That(view.DownloadModel.Items.OfType<DownloadRowModel>().Single(r => r.Id == id).Actions,
                Does.Not.Contain(Core.Acquisition.DownloadAction.Follow));
            Assert.That(view.Named<Button>("DownloadAction.Follow." + id), Is.Null);
        });
    }

    [AvaloniaTest]
    public async Task ADiscographyWithAnAlbumNotFoundOffersTheSubscriptionToo()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        await using var view = new Screen(rig);
        var id = await FinishedDiscographyAsync(rig);
        await rig.Work.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE download_job SET state='failed', reason='partial_album' WHERE id=@id", ("@id", id));
            c.Execute("UPDATE download_job SET state='failed', reason='no_matching_copy' WHERE id=(SELECT max(id) FROM download_job WHERE parent_id=@id)",
                ("@id", id));
        });
        await view.Follows.LoadAsync();

        view.Shell.OpenDownloads();
        await view.DownloadModel.RefreshAsync();
        view.WaitFor(() => view.Named<Button>("DownloadAction.Follow." + id) is not null);
    }

    [Test]
    public async Task TheSubscriptionOfferedAfterABandcampDiscographyFollowsItsBandcampPage()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var first = Edition(1, "first", "First", "group-first");
        var id = (await rig.Downloads.StartAsync(new("Radiohead", NetworkId: "https://radiohead.bandcamp.com", Source: "Bandcamp"), null,
            [Prepare(first, Copy(first, "first-copy")), Prepare(first with { Id = "other" }, Copy(first, "other-copy"))], false, false))!.Value;

        var target = DownloadsViewModel.FollowTargetOf((await rig.Work.Store.GetAsync(id))!);

        Assert.That((target.Source, target.SourceId), Is.EqualTo(("Bandcamp", "https://radiohead.bandcamp.com")));
    }

    // A discography of Radiohead whose two albums were downloaded.
    private static async Task<long> FinishedDiscographyAsync(DiscographyRig rig)
    {
        var first = Edition(1, "first", "First", "group-first");
        var second = Edition(1, "second", "Second", "group-second");
        var id = (await rig.Downloads.StartAsync(new("Radiohead"), FollowAnswers.Radiohead,
            [Prepare(first, Copy(first, "first-copy")), Prepare(second, Copy(second, "second-copy"))], false, false))!.Value;
        var now = rig.Work.Library.Time.GetUtcNow().ToUnixTimeMilliseconds();
        await rig.Work.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE download_job SET state='imported', reason=NULL, finished_at=@now",
            ("@now", now)));
        return id;
    }

    private static Task NewReleaseAsync(DiscographyRig rig, long artistId, FollowAnswers.Group group) =>
        rig.Work.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT OR REPLACE INTO follow_release(artist_id,release_key,title,types,first_release_date,found_at,is_new)
            VALUES(@id,@key,@title,1,@date,@now,1)
            """, ("@id", artistId), ("@key", group.Id), ("@title", group.Title), ("@date", group.Date),
            ("@now", rig.Work.Library.Time.GetUtcNow().ToUnixTimeMilliseconds())));
}
