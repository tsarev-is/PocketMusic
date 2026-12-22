using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Sharing;
using PocketMusic.Core.Sources.Soulseek;
using PocketMusic.DesignSystem;
using PocketMusic.Downloads;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Search;
using PocketMusic.Tests.Shell;
using PocketMusic.Tests.Sources.Soulseek;

namespace PocketMusic.Tests.Sharing;

/// <summary>
/// What a track is shared by: the page of its source or the shared collection of Soulseek, and the way of the link on the other phone.
/// </summary>
public sealed class TrackSharingTests
{
    private static TrackSharing Sharing(SoulseekFixture fixture) =>
        new(fixture.Library.Writer, new NetworkTrackStore(fixture.Library.Writer, fixture.Library.Time), fixture.Session);

    private static async Task<string> AddTrackAsync(SoulseekFixture fixture)
    {
        var path = AudioFiles.Tagged(Path.Combine(fixture.Library.LibraryRoot, "Artist", "Album", "first.mp3"), "First", "Artist", "Album");
        await fixture.Library.ScanAsync();
        return path;
    }

    private static Task ProvenanceAsync(SoulseekFixture fixture, string reference, string? url, string? json = null) => fixture.Library.Writer.ExecuteAsync(c => c.Execute("""
        INSERT INTO provenance(file_id,source,source_id,url,fetched_at,verification_json)
        SELECT file_id,'download',@id,@url,(SELECT coalesce(max(fetched_at),0)+1 FROM provenance),@json FROM track_file WHERE track_id=1
        """, ("@id", reference), ("@url", url), ("@json", json)));

    [Test]
    public async Task AFileGoesThroughSoulseekOnlyWhileTheCollectionIsShared()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        var path = await AddTrackAsync(fixture);
        var sharing = Sharing(fixture);
        Assert.That((await sharing.ReadAsync(1))!.Block, Is.EqualTo(TrackShareBlock.SoulseekOff), "nobody is signed in");

        await fixture.SignInAsync();
        Assert.That((await sharing.ReadAsync(1))!.Block, Is.EqualTo(TrackShareBlock.SharingOff));
        Assert.That(fixture.Session.Preferences.Share, Is.False, "asking never switches sharing on");

        await fixture.Session.SetShareAsync(true, confirmed: true);
        var share = (await sharing.ReadAsync(1))!;
        Assert.That((share.Title, share.Artist, share.Page, share.Block), Is.EqualTo(("First", "Artist", (string?)null, TrackShareBlock.None)));
        Assert.That((share.File!.User, share.File.Path, share.File.Size, share.File.Album),
            Is.EqualTo(("fake-owner", @"Library\Artist\Album\first.mp3", new FileInfo(path).Length, "Album")));
        Assert.That(fixture.Shares.Browse().Single().Name + "\\first.mp3", Is.EqualTo(share.File.Path), "the path the peers see");

        await fixture.Session.SetEnabledAsync(false);
        Assert.That((await sharing.ReadAsync(1))!.Block, Is.EqualTo(TrackShareBlock.SoulseekOff));
        await fixture.Session.SetEnabledAsync(true);
        File.Delete(path);
        Assert.That((await sharing.ReadAsync(1))!.Block, Is.EqualTo(TrackShareBlock.NotInCollection));
        Assert.That(await sharing.ReadAsync(99), Is.Null);
    }

    [Test]
    public async Task ADownloadedTrackIsSharedByThePageOfItsSource()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await AddTrackAsync(fixture);
        var sharing = Sharing(fixture);
        await ProvenanceAsync(fixture, "YouTubeMusic:dQw4w9WgXcQ", "https://music.youtube.com/watch?v=dQw4w9WgXcQ&si=abc");
        var share = (await sharing.ReadAsync(1))!;
        Assert.That((share.Page, share.File, share.Block), Is.EqualTo(("https://music.youtube.com/watch?v=dQw4w9WgXcQ", (SoulseekLink?)null, TrackShareBlock.None)));

        await ProvenanceAsync(fixture, "Bandcamp:101", "https://artist.bandcamp.com/track/first", """{"releaseId":"103","bandId":"12"}""");
        Assert.That((await sharing.ReadAsync(1))!.Page, Is.EqualTo("https://artist.bandcamp.com/track/first#pocketmusic=12.101.103"));

        // The ID of the page was not kept with older downloads, the finished job still has it.
        await ProvenanceAsync(fixture, "Bandcamp:102", "https://artist.bandcamp.com/track/second", "{}");
        Assert.That((await sharing.ReadAsync(1))!.Page, Is.EqualTo("https://artist.bandcamp.com/track/second"));
        await fixture.Downloads.Store.EnqueueAsync(new(DownloadKind.Track, new("Bandcamp", "102", "https://artist.bandcamp.com/track/second", "Second")
        {
            Link = new(LinkType.Track, BandId: "13"),
        }));
        Assert.That((await sharing.ReadAsync(1))!.Page, Is.EqualTo("https://artist.bandcamp.com/track/second#pocketmusic=13.102"));

        await ProvenanceAsync(fixture, "Soulseek:cGVlcg.cGF0aA", "soulseek:cGVlcg.cGF0aA:100");
        share = (await sharing.ReadAsync(1))!;
        Assert.That((share.Page, share.Block), Is.EqualTo(((string?)null, TrackShareBlock.SoulseekOff)), "the peer it came from is not given away");
    }

    [Test]
    public async Task ALostConnectionComesBackByItselfWhileALinkIsOut()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await AddTrackAsync(fixture);
        await fixture.SignInAsync();
        await fixture.Session.SetShareAsync(true, confirmed: true);
        await fixture.Session.OfferAsync();
        Assert.That(fixture.Session.SharingActive, Is.True);

        fixture.Wire.Disconnect();
        Assert.That(fixture.Session.SharingActive, Is.False);
        for (var i = 0; i < 20 && !fixture.Session.SharingActive; i++)
        {
            fixture.Library.Time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }

        Assert.That(fixture.Session.SharingActive, Is.True);
    }

    [Test]
    public async Task ASentLinkKeepsTheClientOnlineOnlyWhileTheAppIsOpen()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await AddTrackAsync(fixture);
        await fixture.SignInAsync();
        await fixture.Session.SetShareAsync(true, confirmed: true);
        await fixture.Session.OfferAsync();
        for (var i = 0; i < 5; i++)
        {
            fixture.Library.Time.Advance(TimeSpan.FromMinutes(5));
            await Task.Delay(20);
        }
        Assert.That(fixture.Session.SharingActive, Is.True, "without a link the client sleeps after five minutes");

        fixture.Session.SetForeground(false);
        await DownloadHarness.WaitUntilAsync(() => !fixture.Wire.Connected, "the client to leave with the app");
        Assert.That(fixture.Session.SharingActive, Is.False);
        fixture.Session.SetForeground(true);
        await DownloadHarness.WaitUntilAsync(() => fixture.Session.SharingActive, "the client to come back with the app");

        // The next start of the process.
        fixture.Session.SetForeground(false);
        await DownloadHarness.WaitUntilAsync(() => !fixture.Wire.Connected, "the client to leave again");
        var wire = new FakeSoulseekWire();
        using (var next = fixture.NewSession(wire))
        {
            next.SetForeground(true);
            await DownloadHarness.WaitUntilAsync(() => next.SharingActive, "the client of the next start");
        }

        fixture.Library.Time.Advance(TimeSpan.FromDays(8));
        fixture.Session.SetForeground(true);
        await Task.Delay(50);
        Assert.That(fixture.Wire.Connected, Is.False, "the offer is over after a week");
    }

    [AvaloniaTest]
    public async Task AReceivedFileIsDownloadedFromThatPeerAndPublished()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await fixture.SignInAsync();
        fixture.BuildRunner();
        var audio = await File.ReadAllBytesAsync(AudioFiles.Tagged(Path.Combine(fixture.Library.Root, "recording.mp3"), "Title", "Artist", "Album"));
        fixture.Wire.Download = (_, path, _, _, token) => File.WriteAllBytesAsync(path, audio, token);
        fixture.Downloads.Verifier.Probe = _ => new(true, 60_000);
        var link = new SoulseekLink("friend", @"Library\Artist\Album\first.mp3", audio.Length, "First", "Artist", "Album", 60_000);
        using var messages = new SnackbarQueue(fixture.Library.Time, new DesignBehaviorTests.Timeout());
        using var services = new ServiceCollection().BuildServiceProvider();
        var intake = new LinkIntake(fixture.Coordinator, messages, services);

        await intake.ReceiveAsync(SharedTrackText.Build(new("First", "Artist", null, link, TrackShareBlock.None), "Вставьте в поиск.")!);
        ShellHarness.PumpUntil(() => messages.Current is not null);
        Assert.That(messages.Current!.Text, Is.EqualTo("Ссылка добавлена в загрузки"));
        messages.Dismiss(messages.Current);
        await fixture.Runner.RunAsync();

        var job = (await fixture.Downloads.Store.GetAllAsync()).Single();
        Assert.That((job.State, job.Title, job.Artist), Is.EqualTo((DownloadState.Imported, "First", "Artist")), job.ErrorDetail);
        Assert.That(fixture.Wire.Transfers.First(), Is.EqualTo(("friend", @"Library\Artist\Album\first.mp3", 0L)));
        await intake.ReceiveAsync(link.Address);
        ShellHarness.PumpUntil(() => messages.Current is not null);
        Assert.That(messages.Current!.Text, Is.EqualTo("Уже в коллекции"));
    }

    [AvaloniaTest]
    public async Task WithoutSoulseekTheDownloadWaitsAndTheSnackbarLeadsToItsSettings()
    {
        await using var fixture = await SoulseekFixture.CreateAsync();
        await AddTrackAsync(fixture);
        fixture.BuildRunner();
        await using var shell = ShellHarness.Create();
        using var messages = new SnackbarQueue(fixture.Library.Time, new DesignBehaviorTests.Timeout());
        using var services = new ServiceCollection().AddSingleton<INavigator>(shell.Navigator).BuildServiceProvider();
        var intake = new LinkIntake(fixture.Coordinator, messages, services);
        var link = new SoulseekLink("friend", @"Library\Artist\Album\song.mp3", 1000, "Song", "Artist");

        await intake.ReceiveAsync(link.Address);
        ShellHarness.PumpUntil(() => messages.Current is not null);
        Assert.That((messages.Current!.Text, messages.Current.ActionLabel), Is.EqualTo(("Загрузка начнётся, когда вы включите Soulseek и войдёте в него", "Настройки")));
        messages.Activate(messages.Current);
        Assert.That(shell.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new SettingsSoulseekRef()));
        var job = (await fixture.Downloads.Store.GetAllAsync()).Single();
        Assert.That((job.State, job.Reason), Is.EqualTo((DownloadState.WaitingForUser, DownloadReason.SignInRequired)));

        // One of two links fails: the message tells it too.
        await fixture.Library.Writer.ExecuteAsync(c => c.Execute(
            "CREATE TEMP TRIGGER full BEFORE INSERT ON download_job WHEN new.title = 'Bad' BEGIN SELECT RAISE(ABORT, 'full'); END"));
        await intake.ReceiveAsync(new SoulseekLink("friend", @"Library\bad.mp3", 1000, "Bad", "Artist").Address + " "
            + new SoulseekLink("friend", @"Library\good.mp3", 1000, "Good", "Artist").Address);
        ShellHarness.PumpUntil(() => messages.Current is not null);
        Assert.That(messages.Current!.Text, Is.EqualTo("Загрузка начнётся, когда вы включите Soulseek и войдёте в него · не удалось: 1"));

        await fixture.SignInAsync();
        await fixture.Coordinator.RefreshSoulseekJobsAsync();
        Assert.That((await fixture.Downloads.JobAsync(job.Id)).State, Is.EqualTo(DownloadState.Queued));

        Assert.That(await fixture.Coordinator.ReceiveLinkAsync(DownloadLinks.Parse((link with { User = "fake-owner", Path = @"Library\Artist\Album\first.mp3" }).Address)!),
            Is.EqualTo(1), "a link this phone sent itself opens its own track");
    }

    [AvaloniaTest]
    public async Task ALinkOpenedByAnotherAppWaitsOnItsCard()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        var rig = SearchRig.Start(golden: false);
        await using var shell = rig.Harness;
        shell.Shell.SelectTab(TabId.Home);
        using var services = new ServiceCollection().AddSingleton(shell.Shell).BuildServiceProvider();
        var intake = new LinkIntake(downloads.Coordinator, shell.Snackbars, services);
        var link = new SoulseekLink("friend", @"Library\Artist\song.mp3", 1000, "Song", "Artist");

        await intake.OfferAsync(link.Address);
        ShellHarness.PumpUntil(() => shell.Find<Avalonia.Controls.Button>("DownloadLink") is not null);
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Search));
        Assert.That(shell.Get<Avalonia.Controls.Button>("DownloadLink").Content, Is.EqualTo("Скачать по ссылке · Soulseek"));
        Assert.That(rig.Model.Query, Does.StartWith("Artist - Song pocketmusic://"));
        Assert.That(await downloads.Store.GetAllAsync(), Is.Empty);

        await intake.OfferAsync("pocketmusic://soulseek?user=x");
        ShellHarness.PumpUntil(() => shell.Snackbars.Current is not null);
        Assert.That(shell.Snackbars.Current!.Text, Is.EqualTo("В тексте нет ссылки"));
    }

    [AvaloniaTest]
    public async Task ASharedLinkOpensTheCardOfItsTrackOverTheScreen()
    {
        await using var downloads = await DownloadHarness.CreateAsync();
        var rig = SearchRig.Start(golden: false);
        await using var shell = rig.Harness;
        shell.Shell.SelectTab(TabId.Home);
        var sheets = new SheetPresenter();
        sheets.Attach(shell.View.Sheets);
        using var services = new ServiceCollection().AddSingleton(shell.Shell).AddSingleton(sheets).BuildServiceProvider();
        var intake = new LinkIntake(downloads.Coordinator, shell.Snackbars, services);
        const string page = "https://music.youtube.com/watch?v=dQw4w9WgXcQ";

        await intake.OpenSharedTrackAsync(ShareLinks.Read(ShareLinks.Wrap(page, "Закрой за мной дверь, я ухожу", "Кино"))!);
        ShellHarness.PumpUntil(() => shell.View.Sheets.Current is not null);
        var texts = shell.View.Sheets.Current!.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>().Select(t => t.Text ?? "").ToList();
        Assert.Multiple(() =>
        {
            Assert.That(texts, Does.Contain("Закрой за мной дверь, я ухожу"));
            Assert.That(texts.Any(text => text.Contains("Кино", StringComparison.Ordinal)), Is.True, string.Join(" | ", texts));
            Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Home), "the card opens over the screen that is shown");
            Assert.That(rig.Model.Query, Is.Empty);
        });
        Assert.That(await downloads.Store.GetAllAsync(), Is.Empty, "nothing is downloaded without a press");
        shell.View.Sheets.TryCloseTop();
        ShellHarness.PumpUntil(() => shell.View.Sheets.Current is null);

        // A link sent before the names rode along waits in the search, as before.
        await intake.OpenSharedTrackAsync(ShareLinks.Read(ShareLinks.Wrap(page))!);
        ShellHarness.PumpUntil(() => shell.Find<Avalonia.Controls.Button>("DownloadLink") is not null);
        Assert.That((shell.Shell.SelectedTab.Id, rig.Model.Query, shell.View.Sheets.Current), Is.EqualTo((TabId.Search, page, (DesignSystem.Controls.BottomSheet?)null)));
    }

    [AvaloniaTest]
    public async Task APastedMessageKeepsTheLinkOfItsLastLine()
    {
        var rig = SearchRig.Start(golden: false);
        await using var shell = rig.Harness;
        var link = new SoulseekLink("friend", @"Library\Artist\song.mp3", 1000, "Song", "Artist");
        rig.View.Field.ClipboardReader = () => Task.FromResult<string?>(SharedTrackText.Build(new("Song", "Artist", null, link, TrackShareBlock.None), "Вставьте в поиск."));
        await rig.View.Field.PasteAsync();
        ShellHarness.PumpUntil(() => shell.Find<Avalonia.Controls.Button>("DownloadLink") is not null);
        Assert.That(rig.Model.Link!.Soulseek, Is.EqualTo(link));

        rig.View.Field.Box.Text = "";
        rig.View.Field.ClipboardReader = () => Task.FromResult<string?>("Artist - Song\nhttps://music.youtube.com/watch?v=dQw4w9WgXcQ");
        await rig.View.Field.PasteAsync();
        ShellHarness.PumpUntil(() => rig.Model.Link?.Source == "YouTubeMusic");
        Assert.That(rig.Model.Link!.Id, Is.EqualTo("dQw4w9WgXcQ"));
    }
}
