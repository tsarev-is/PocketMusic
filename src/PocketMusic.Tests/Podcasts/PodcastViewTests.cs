using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Podcasts;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Podcasts;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;
using static PocketMusic.Tests.Podcasts.PodcastRig;

namespace PocketMusic.Tests.Podcasts;

internal sealed class PodcastScene : IDisposable
{
    internal Window Window { get; }
    internal SheetHost Host { get; }
    internal PodcastView View { get; }

    internal PodcastScene(PodcastRig rig, NavRef page, bool large = false)
    {
        View = new PodcastView(rig.Model, page);
        Host = new SheetHost { Page = View };
        Window = DesignTestApp.Show(Host, font: large ? new DesignControlTests.Font(2) : null);
        Wait(() => !rig.Model.Busy);
    }

    internal IEnumerable<T> All<T>() where T : Control => Window.GetVisualDescendants().OfType<T>();
    internal T Get<T>(string name) where T : Control => All<T>().First(t => t.Name == name);
    internal void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Pump();
    }

    internal void Wait(Func<bool> done)
    {
        ShellHarness.PumpUntil(done);
        Pump();
    }

    internal void Pump()
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }
    }

    public void Dispose() => Window.Close();
}

public sealed class PodcastViewTests
{
    [AvaloniaTest]
    public async Task EpisodeTransportReplacesMusicControlsAndOffersSleep()
    {
        await using var shell = ShellHarness.Create();
        shell.StartAlbum();
        shell.Playback.Engine.StartEpisode(new Episode("item", 1, "Космос", "Звёзды", 0, 240000,
            new Uri("https://audio.example/item"), "audio/mpeg", 6, 0, false, 15, null, false));
        shell.Pump();
        shell.OpenNowPlaying();
        Assert.That((shell.Session.Title, shell.Session.Artist), Is.EqualTo(("Звёзды", "Космос")));
        Assert.That(shell.Get<Control>("NowPlayingSeek").IsVisible);
        Assert.That(shell.Get<Control>("FavoriteToggle").IsVisible, Is.False);
        Assert.That(shell.Get<Button>("EpisodeSpeed").Content, Is.EqualTo("1,5×"));
        Assert.That(AutomationProperties.GetName(shell.Get<Button>("PreviousButton")), Is.EqualTo("Назад 15 с"));
        Assert.That(AutomationProperties.GetName(shell.Get<Button>("NextButton")), Is.EqualTo("Вперёд 30 с"));
        shell.Click("NextButton");
        shell.Pump();
        Assert.That(shell.Playback.PositionMs, Is.EqualTo(30000));
        shell.Click("PreviousButton");
        shell.Pump();
        Assert.That(shell.Playback.PositionMs, Is.EqualTo(15000));
        shell.Click("TimerButton");
        shell.Pump();
        Assert.That(AutomationProperties.GetName(shell.Get<Button>("TimerEndOfTrack")), Does.Contain("конца эпизода"));
    }

    [AvaloniaTest]
    public async Task OptInEmptyLinkAndSeparateSearchConsent()
    {
        await using var rig = await CreateAsync(false);
        using var scene = new PodcastScene(rig, new PodcastsRef());
        Assert.That(scene.All<TextBlock>().Select(t => t.Text), Does.Not.Contain(PodcastConsent.Explanation));
        scene.Click(scene.Get<Button>("PodcastEnable"));
        Assert.That(scene.Get<TextBlock>("PodcastConsentSheet").Text, Does.Contain("счётчиков").And.Contains("сетевой адрес"));
        Assert.That(rig.Services.Podcasts.Enabled, Is.False);
        scene.Click(scene.Get<Button>("PodcastConsentAccept"));
        scene.Wait(() => rig.Services.Podcasts.Enabled && !rig.Model.Busy && scene.All<SettingsRow>().Any(r => r.Name == "PodcastLink"));
        Assert.That(scene.Get<Border>("PodcastEmpty").GetVisualDescendants().OfType<TextBlock>().Single().Text, Does.Contain("подкаст"));
        foreach (var action in new[] { "PodcastSearch", "PodcastLink", "PodcastOpml" })
        {
            var row = scene.Get<SettingsRow>(action);
            Assert.That(row.Icon, Is.Not.Null.And.Not.Empty);
            Assert.That(row.FindAncestorOfType<SettingsCard>(), Is.Not.Null);
        }
        scene.Click((Button)scene.Get<SettingsRow>("PodcastSearch").FocusTarget);
        Assert.That(scene.Get<TextBlock>("PodcastSearchConsentSheet").Text, Does.Contain("itunes.apple.com"));
        scene.Click(scene.Get<Button>("PodcastSearchConsentLater"));
        Assert.That(rig.Http.Calls, Is.Empty);
        scene.Click((Button)scene.Get<SettingsRow>("PodcastLink").FocusTarget);
        var address = scene.Get<TextBox>("PodcastAddress");
        Assert.That(address.IsFocused, Is.True);
        address.Text = Link;
        scene.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        scene.Wait(() => !rig.Model.Busy);
        Assert.That(rig.Model.Shows.Single().Title, Is.EqualTo("Космос"));
        Assert.That(rig.Services.PodcastSearch.Enabled, Is.False);
        Assert.That(rig.Http.Calls.Single().AbsoluteUri, Is.EqualTo(Link));
    }

    [AvaloniaTest]
    public async Task LoadingFailureCachedRowsAtLargeFontAndRemainingMinutes()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        await rig.Store.ProgressAsync(item, 480000, false);
        using var scene = new PodcastScene(rig, new PodcastRef(item.PodcastId), true);
        var row = scene.Get<ItemRow>("PodcastEpisode");
        Assert.That(AutomationProperties.GetName(row.Surface), Does.Contain("осталось 12 минут"));
        Assert.That(row.Bounds.Width, Is.LessThanOrEqualTo(scene.Window.Width));
        Assert.That(row.Bounds.Height, Is.GreaterThanOrEqualTo(56));
        var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = (_, _) => answer.Task;
        var refresh = rig.Model.RefreshAsync(true);
        Assert.That(scene.Get<ProgressIndicator>("PodcastLoading").IsVisible);
        answer.SetException(new HttpRequestException());
        await refresh;
        scene.Pump();
        Assert.That(scene.Get<TextBlock>("PodcastMessage").Text, Is.EqualTo("Не удалось обновить, покажем сохранённое"));
        Assert.That(scene.Get<ItemRow>("PodcastEpisode").IsEffectivelyVisible);
        rig.Http.Handler = (_, _) => Task.FromResult(Reply("<html/>"u8.ToArray()));
        await rig.Model.SubscribeAsync("https://web.example");
        Assert.That(rig.Model.Message, Is.EqualTo("По этой ссылке нет ленты подкаста"));
    }

    [AvaloniaTest]
    public async Task OpmlConfirmationBeforeAnyRequestAndExportHasOnlyTitlesAndAddresses()
    {
        await using var rig = await CreateAsync();
        using var scene = new PodcastScene(rig, new PodcastsRef());
        var list = Opml.Read(Fixture("list.opml"));
        scene.View.Confirm(list);
        scene.Pump();
        Assert.That(scene.All<TextBlock>().Select(t => t.Text), Does.Contain("Подписаться на 12 подкастов"));
        Assert.That(rig.Http.Calls, Is.Empty);
        scene.Click(scene.Get<Button>("PodcastImportAccept"));
        scene.Wait(() => !rig.Model.Busy);
        Assert.That(rig.Model.Shows, Has.Count.EqualTo(12));
        Assert.That(rig.Http.Calls.Count, Is.EqualTo(12));
        await rig.Model.ExportAsync();
        var data = File.ReadAllBytes(Path.Combine(rig.Library.CollectionRoot, "Playlists", "podcasts.opml"));
        Assert.That(Opml.Read(data).Select(row => row.Feed), Is.EquivalentTo(list.Select(row => row.Feed)));
        Assert.That(System.Text.Encoding.UTF8.GetString(data), Does.Not.Contain("Эпизод").And.Not.Contain("Звёзды"));
    }

    [AvaloniaTest]
    public async Task OwnerActionsRunWhileTheFeedIsStillLoading()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        using var scene = new PodcastScene(rig, new PodcastsRef());
        var item = rig.Model.Episodes.Single();
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = (request, _) =>
        {
            if (request.RequestUri!.AbsoluteUri != Link)
                return Task.FromResult(Reply(Feed()));
            loading.TrySetResult();
            return response.Task;
        };
        var refreshing = rig.Model.RefreshAsync(true);
        await loading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await rig.Model.DownloadAsync(item);
            Assert.That((await rig.Store.EpisodesAsync()).Single().Pending, Is.True);
            await rig.Model.SubscribeAsync("https://other.example/feed");
            Assert.That(await rig.Store.ShowsAsync(), Has.Count.EqualTo(2));
            Assert.That(refreshing.IsCompleted, Is.False);
        }
        finally
        {
            response.SetResult(Reply(Feed()));
            await refreshing;
        }
    }

    [AvaloniaTest]
    public async Task ImportPersistsBeforeNetworkAndContinuesOffPage()
    {
        await using var rig = await CreateAsync();
        using var scene = new PodcastScene(rig, new PodcastsRef());
        var list = Opml.Read(Fixture("list.opml"));
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Http.Handler = async (request, token) =>
        {
            sent.TrySetResult();
            await proceed.Task.WaitAsync(token);
            if (request.RequestUri == list[0].Feed)
                throw new HttpRequestException();
            return Reply(Feed());
        };
        var import = rig.Model.ImportAsync(list);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That((await rig.Store.ShowsAsync()).Select(show => show.Title), Is.EquivalentTo(list.Select(row => row.Title)));
        scene.Host.Page = new StackPanel();
        scene.Pump();
        proceed.SetResult();
        await import.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.That(rig.Http.Calls.Count, Is.EqualTo(12));
        Assert.That(await rig.Store.EpisodesAsync(), Has.Count.EqualTo(11));
        Assert.That((await rig.Store.ShowsAsync()).Single(show => show.LastFailed).Title, Is.EqualTo(list[0].Title));
    }

    [AvaloniaTest]
    public async Task CheckpointKeepsTheRowAndUnknownDurationHiddenUntilMeasured()
    {
        await using var rig = await CreateAsync();
        rig.Http.Handler = (_, _) => Task.FromResult(Reply(Fixture("windows1251.rss")));
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        using var scene = new PodcastScene(rig, new PodcastRef(item.PodcastId));
        var row = scene.Get<ItemRow>("PodcastEpisode");
        Assert.That(AutomationProperties.GetName(row.Surface), Does.Not.Contain("осталось").And.Not.Contain("0:00"));
        await rig.Store.ProgressAsync(item, 60000, false, measured: 180000);
        scene.Wait(() => AutomationProperties.GetName(row.Surface)?.Contains("осталось 2 минуты") == true);
        Assert.That(scene.Get<ItemRow>("PodcastEpisode"), Is.SameAs(row));
        await rig.Model.RunAsync(_ => throw new InvalidDataException(), "Не удалось прочитать файл OPML");
        Assert.That(rig.Model.Message, Is.EqualTo("Не удалось прочитать файл OPML"));
    }

    [AvaloniaTest]
    public async Task AnActionLeavesTheListWhereItIs()
    {
        await using var rig = await CreateAsync();
        var about = string.Concat(Enumerable.Repeat("Длинное описание подкаста. ", 60));
        rig.Http.Handler = (_, _) => Task.FromResult(Reply(System.Text.Encoding.UTF8.GetBytes(
            System.Text.Encoding.UTF8.GetString(Feed(30)).Replace("<item><title>Эпизод 0<", $"<description>{about}</description><item><title>Эпизод 0<", StringComparison.Ordinal))));
        await rig.Refresh.SubscribeAsync(Link);
        using var scene = new PodcastScene(rig, new PodcastRef((await rig.Store.ShowsAsync()).Single().Id));
        var scroll = scene.Get<ListBox>("PodcastRows").GetVisualDescendants().OfType<ScrollViewer>().First();
        for (var i = 0; i < 40 && !(scene.All<ItemRow>().FirstOrDefault(r => r.Name == "PodcastEpisode") is { } first && Top(first) < 300); i++)
        {
            scroll.Offset += new Avalonia.Vector(0, 50);
            scene.Pump();
        }
        var row = scene.Get<ItemRow>("PodcastEpisode");
        var top = Top(row);

        await rig.Model.RunAsync(_ => Task.CompletedTask, "");
        scene.Pump();

        Assert.That(scene.Get<ItemRow>("PodcastEpisode"), Is.SameAs(row));
        Assert.That(Top(row), Is.EqualTo(top).Within(0.5));

        // A download that ends changes one row and moves nothing.
        await rig.Downloads.EnqueueAsync(rig.Model.Episodes.OrderByDescending(e => e.Published).Skip(1).First());
        scene.Wait(() => scene.All<ItemRow>().Any(r => AutomationProperties.GetName(r.Surface)?.Contains("В загрузках") == true));
        Assert.That(Top(row), Is.EqualTo(top).Within(0.5));

        double Top(ItemRow item) => Avalonia.VisualExtensions.TranslatePoint(item, default, scene.Window)!.Value.Y;
    }

    [AvaloniaTest]
    public async Task TheAutomaticSwitchTurnsThereAndBackAndItsTextStandsUnderTheOthers()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        using var scene = new PodcastScene(rig, new PodcastRef((await rig.Store.ShowsAsync()).Single().Id));
        foreach (var expected in new[] { true, false, true })
        {
            scene.Click((Button)scene.Get<SettingsRow>("PodcastAutomatic").FocusTarget);
            scene.Wait(() => !rig.Model.Busy);
            Assert.That((await rig.Store.ShowsAsync()).Single().Automatic, Is.EqualTo(expected));
            Assert.That(scene.Get<SettingsRow>("PodcastAutomatic").IsOn, Is.EqualTo(expected));
        }
        foreach (var name in new[] { "PodcastAutomatic", "PodcastRemove" })
        {
            var text = scene.Get<SettingsRow>(name).GetVisualDescendants().OfType<TextBlock>().First(t => t.IsEffectivelyVisible);
            Assert.That(Avalonia.VisualExtensions.TranslatePoint(text, default, scene.Window)!.Value.X, Is.EqualTo(16).Within(0.5), name);
        }
    }

    [AvaloniaTest]
    public async Task FailedDownloadIsVisibleAndRemovalNeedsConfirmation()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        await rig.Downloads.EnqueueAsync(item);
        rig.Http.Handler = (_, _) => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Forbidden));
        await rig.Downloads.RunAsync(default);
        using var scene = new PodcastScene(rig, new PodcastRef(item.PodcastId));
        Assert.That(AutomationProperties.GetName(scene.Get<ItemRow>("PodcastEpisode").Surface), Does.Contain("Не удалось скачать"));
        scene.Click((Button)scene.Get<SettingsRow>("PodcastRemove").FocusTarget);
        Assert.That(await rig.Store.ShowsAsync(), Has.Count.EqualTo(1));
        scene.Click(scene.Get<Button>("PodcastRemoveConfirm"));
        scene.Wait(() => !rig.Model.Busy);
        Assert.That(await rig.Store.ShowsAsync(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task ADownloadThatWaitsCanBeGivenUp()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        var item = (await rig.Store.EpisodesAsync()).Single();
        await rig.Downloads.EnqueueAsync(item);
        using var scene = new PodcastScene(rig, new PodcastRef(item.PodcastId));

        scene.Click(scene.All<Button>().Single(b => AutomationProperties.GetName(b) == "Действия · Эпизод 0"));
        scene.Click((Button)scene.All<SettingsRow>().Single(r => r.Label == "Удалить загрузку").FocusTarget);
        scene.Wait(() => !rig.Model.Busy);

        Assert.That((await rig.Store.EpisodesAsync()).Single().Pending, Is.False);
    }

    [AvaloniaTest]
    public async Task AnEpisodeWithoutADateHasNoneOnTheScreen()
    {
        await using var rig = await CreateAsync();
        rig.Http.Handler = (_, _) => Task.FromResult(Reply(System.Text.Encoding.UTF8.GetBytes(System.Text.RegularExpressions.Regex.Replace(
            System.Text.Encoding.UTF8.GetString(Feed()), "<pubDate>.*?</pubDate>", ""))));
        await rig.Refresh.SubscribeAsync(Link);
        using var scene = new PodcastScene(rig, new PodcastRef((await rig.Store.ShowsAsync()).Single().Id));
        Assert.That(AutomationProperties.GetName(scene.Get<ItemRow>("PodcastEpisode").Surface), Does.Contain("Эпизод 0").And.Not.Contain("1970"));
    }

    [AvaloniaTest]
    public async Task AnExportThatFailsKeepsTheFileSavedBefore()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        using var scene = new PodcastScene(rig, new PodcastsRef());
        await rig.Model.ExportAsync();
        await rig.Model.SubscribeAsync("https://second.example/feed");
        Assert.That(rig.Model.Shows, Has.Count.EqualTo(2));
        rig.Files.IsFull = true;
        var folder = Path.Combine(rig.Library.CollectionRoot, "Playlists");
        var foreign = Path.Combine(folder, ".podcasts.opml.tmp");
        File.WriteAllText(foreign, "somebody else's");

        await rig.Model.ExportAsync();

        Assert.That(rig.Model.Message, Is.EqualTo(Resources.Strings.Podcasts_ExportFailed));
        Assert.That(Directory.GetFiles(folder).Select(Path.GetFileName), Is.EquivalentTo(new[] { "podcasts.opml", ".podcasts.opml.tmp" }));
        Assert.That(Opml.Read(File.ReadAllBytes(Path.Combine(folder, "podcasts.opml"))).Single().Feed.AbsoluteUri, Is.EqualTo(Link));

        rig.Files.IsFull = false;
        await rig.Model.ExportAsync();
        Assert.That(Opml.Read(File.ReadAllBytes(Path.Combine(folder, "podcasts.opml"))), Has.Count.EqualTo(2));
        Assert.That(File.ReadAllText(foreign), Is.EqualTo("somebody else's"));
    }

    [AvaloniaTest]
    public async Task ExportWithoutSubscriptionsKeepsTheFileSavedBefore()
    {
        await using var rig = await CreateAsync();
        await rig.Refresh.SubscribeAsync(Link);
        using var scene = new PodcastScene(rig, new PodcastsRef());
        await rig.Model.ExportAsync();
        await rig.Model.RunAsync(_ => rig.Store.RemoveAsync(rig.Model.Shows.Single().Id), "");

        await rig.Model.ExportAsync();

        Assert.That(rig.Model.Message, Does.StartWith("Чтобы подписаться"));
        var saved = File.ReadAllBytes(Path.Combine(rig.Library.CollectionRoot, "Playlists", "podcasts.opml"));
        Assert.That(Opml.Read(saved).Single().Feed.AbsoluteUri, Is.EqualTo(Link));
    }
}
