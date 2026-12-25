using Microsoft.Extensions.DependencyInjection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Publishing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback;
using PocketMusic.Downloads;
using PocketMusic.Player;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// Where the actions of the rows of «Загрузки» lead, the covers of the rows and the totals of the notification.
/// </summary>
public sealed class DownloadsViewModelTests
{
    private sealed class Navigator(Func<NavRef, bool>? accepts = null) : INavigator
    {
        public List<NavRef> Opened { get; } = [];

        public bool CanOpen(NavRef target) => accepts?.Invoke(target) ?? true;

        public bool Open(NavRef target)
        {
            Opened.Add(target);
            return CanOpen(target);
        }
    }

    private sealed class Covers : ITrackInfoSource
    {
        public string? Hash { get; set; } = "abc";
        public int Reads { get; private set; }
        public TaskCompletionSource<Bitmap?>? Pending { get; set; }

        public Task<IReadOnlyDictionary<long, PlaybackTrack>> GetTracksAsync(IReadOnlyList<long> trackIds)
        {
            Reads++;
            return Task.FromResult<IReadOnlyDictionary<long, PlaybackTrack>>(trackIds.ToDictionary(id => id, id => new PlaybackTrack(id, "Т", null, ArtworkHash: Hash)));
        }

        // A picture is as wide as its name is long: a test tells one from another.
        public Task<Bitmap?> LoadCoverAsync(string? artworkHash, int size) =>
            Pending?.Task ?? Task.FromResult<Bitmap?>(new WriteableBitmap(new PixelSize(artworkHash!.Length, 4), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul));
    }

    private static DownloadsViewModel Model(DownloadHarness h, INavigator navigator, ITrackInfoSource? covers = null, FileSwapService? swaps = null) =>
        new(h.Coordinator, navigator, h.Settings, h.Library.Storage, time: h.Library.Time, covers: covers, libraryEvents: h.Library.Events, swaps: swaps);

    [AvaloniaTest]
    public async Task SharingAnImportedTrackOffersToOpenTheExistingRecording()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var url = "https://youtu.be/existing";
        var id = await h.Coordinator.EnqueueAsync(DownloadLinks.Parse(url)!.Request(true));
        await h.RunAsync();
        var track = (await h.JobAsync(id)).TrackId!.Value;
        var nav = new Navigator();
        using var services = new ServiceCollection().AddSingleton<INavigator>(nav).BuildServiceProvider();
        using var messages = new DesignSystem.SnackbarQueue(h.Library.Time, new DesignBehaviorTests.Timeout());
        await new Downloads.LinkIntake(h.Coordinator, messages, services).ReceiveAsync(url);
        ShellHarness.PumpUntil(() => messages.Current is not null);
        Assert.That((await h.Store.GetAllAsync()).Select(job => job.Id), Is.EqualTo(new[] { id }));
        var snackbar = messages.Current!;
        Assert.That((snackbar.Text, snackbar.ActionLabel), Is.EqualTo(("Уже в коллекции", "Открыть")));
        messages.Activate(snackbar);
        var target = nav.Opened.Single();
        Assert.That(target is AlbumRef album ? album.FocusTrackId : ((RecentlyAddedRef)target).TrackIds.Single(), Is.EqualTo(track));
        Assert.That(h.Engine.Units, Has.Count.EqualTo(1));
    }

    [AvaloniaTest]
    [TestCase("https://www.youtube.com/@space")]
    [TestCase("https://www.youtube.com/channel/UCabcdefghijklmnopqrstuv")]
    public async Task ASharedChannelIsOfferedAsAPodcastAndNeverDownloaded(string url)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var nav = new Navigator();
        using var services = new ServiceCollection().AddSingleton<INavigator>(nav).BuildServiceProvider();
        using var messages = new DesignSystem.SnackbarQueue(h.Library.Time, new DesignBehaviorTests.Timeout());
        await new Downloads.LinkIntake(h.Coordinator, messages, services).ReceiveAsync(url);
        ShellHarness.PumpUntil(() => messages.Current is not null);
        Assert.That(await h.Store.GetAllAsync(), Is.Empty);
        var snackbar = messages.Current!;
        Assert.That((snackbar.Text, snackbar.ActionLabel), Is.EqualTo(("Слушать канал как подкаст", "Подписаться")));
        h.Library.Time.Advance(TimeSpan.FromSeconds(7));
        Assert.That(messages.Current, Is.SameAs(snackbar));
        messages.Activate(snackbar);
        Assert.That(nav.Opened.Single(), Is.EqualTo(new PocketMusic.Podcasts.PodcastsRef(url)));
    }

    [AvaloniaTest]
    public async Task ASharedChannelTheOwnerIsSubscribedToOpens()
    {
        await using var h = await DownloadHarness.CreateAsync();
        await using var rig = await Podcasts.PodcastRig.CreateAsync();
        _ = new Podcasts.FakeTube(rig, 3);
        await rig.Refresh.SubscribeAsync(Podcasts.FakeTube.Feed);
        var nav = new Navigator();
        using var services = new ServiceCollection().AddSingleton<INavigator>(nav).AddSingleton(rig.Store).BuildServiceProvider();
        using var messages = new DesignSystem.SnackbarQueue(h.Library.Time, new DesignBehaviorTests.Timeout());
        await new Downloads.LinkIntake(h.Coordinator, messages, services).ReceiveAsync("https://youtube.com/@Space?si=x");
        ShellHarness.PumpUntil(() => nav.Opened.Count > 0);
        Assert.That(nav.Opened.Single(), Is.EqualTo(new PocketMusic.Podcasts.PodcastRef((await rig.Store.ShowsAsync()).Single().Id)));
        Assert.That(messages.Current, Is.Null);
        Assert.That(await h.Store.GetAllAsync(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task AChannelSharedWithOtherLinksLeavesThemToTheDownloads()
    {
        await using var h = await DownloadHarness.CreateAsync();
        using var services = new ServiceCollection().BuildServiceProvider();
        using var messages = new DesignSystem.SnackbarQueue(h.Library.Time, new DesignBehaviorTests.Timeout());
        await new Downloads.LinkIntake(h.Coordinator, messages, services).ReceiveAsync(
            "https://www.youtube.com/@space https://youtu.be/good https://www.youtube.com/playlist?list=PLabcdefghijklmnop");
        ShellHarness.PumpUntil(() => messages.Current is not null);
        Assert.That((await h.Store.GetAllAsync()).Select(job => job.Url).ToArray(), Has.Length.EqualTo(2).And.None.Contains("space"));
        Assert.That(messages.Current!.ActionLabel, Is.EqualTo("Подписаться"));
        messages.Dismiss(messages.Current);
        Assert.That(messages.Current!.Text, Is.EqualTo("Ссылка добавлена в загрузки"));
    }

    [AvaloniaTest]
    public async Task ASharedLinkThatFailsDoesNotTakeTheOthersWithIt()
    {
        await using var h = await DownloadHarness.CreateAsync();
        await FailAsync(h, "INSERT ON download_job WHEN new.url LIKE '%bad%'");
        using var services = new ServiceCollection().BuildServiceProvider();
        using var messages = new DesignSystem.SnackbarQueue(h.Library.Time, new DesignBehaviorTests.Timeout());
        var intake = new Downloads.LinkIntake(h.Coordinator, messages, services);

        await intake.ReceiveAsync("https://youtu.be/bad https://youtu.be/good");
        ShellHarness.PumpUntil(() => messages.Current is not null);
        Assert.That(messages.Current!.Text, Is.EqualTo("Ссылка добавлена в загрузки · не удалось: 1"));
        Assert.That((await h.Store.GetAllAsync()).Single().Url, Does.Contain("good"));

        messages.Dismiss(messages.Current);
        await intake.ReceiveAsync("https://youtu.be/bad");
        ShellHarness.PumpUntil(() => messages.Current is not null);
        Assert.That(messages.Current!.Text, Is.EqualTo("Не удалось выполнить действие. Повторите."));
    }

    [AvaloniaTest]
    public async Task AnActionThatFailsIsToldAndTheListShowsWhatIsThere()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        using var messages = new DesignSystem.SnackbarQueue(h.Library.Time, new DesignBehaviorTests.Timeout());
        using var services = new ServiceCollection().AddSingleton(messages).BuildServiceProvider();
        using var model = Model(h, new Navigator());
        await model.RefreshAsync();
        var host = App.Services;
        try
        {
            App.Services = services;
            await FailAsync(h, "UPDATE ON download_job");
            foreach (var action in new Func<Task>[] { model.PauseAllAsync, () => model.ConfirmCancelAsync(model.Rows[id]), model.ToggleWifiOnlyAsync })
            {
                await action();
                Assert.That(messages.Current?.Text, Is.EqualTo("Не удалось выполнить действие. Повторите."));
                messages.Dismiss(messages.Current!);
            }
        }
        finally { App.Services = host; }

        Assert.That((model.WifiOnly, h.Coordinator.WifiOnly, model.Rows[id].Job.WifiOnly), Is.EqualTo((false, false, false)), "the switch says what holds");
        Assert.That(model.Rows[id].Job.State, Is.EqualTo(DownloadState.Queued));
    }

    [AvaloniaTest]
    public async Task AnActionOfARowThatFailsWithItsListLeavesTheRows()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        using var model = Model(h, new Navigator());
        await model.RefreshAsync();
        await h.Library.Writer.ExecuteAsync(c => c.Execute("ALTER TABLE download_job RENAME TO away"));

        await model.ExecuteAsync(model.Rows[id], DownloadAction.Pause);

        Assert.That(model.Rows.ContainsKey(id), Is.True);
        await h.Library.Writer.ExecuteAsync(c => c.Execute("ALTER TABLE away RENAME TO download_job"));
    }

    // Every such write fails, as on a full disk.
    private static Task FailAsync(DownloadHarness h, string write) => h.Library.Writer.ExecuteAsync(c =>
        c.Execute($"CREATE TEMP TRIGGER full BEFORE {write} BEGIN SELECT RAISE(ABORT, 'full'); END"));

    [AvaloniaTest]
    public async Task SharingBandcampTextOffersFindAndDownloadWithoutCreatingAJob()
    {
        await using var h = await DownloadHarness.CreateAsync();
        await using var shell = ShellHarness.Create();
        using var services = new ServiceCollection().AddSingleton(shell.Shell).BuildServiceProvider();
        using var messages = new DesignSystem.SnackbarQueue(h.Library.Time, new DesignBehaviorTests.Timeout());

        await new Downloads.LinkIntake(h.Coordinator, messages, services).ReceiveAsync("https://example.bandcamp.com/album/synthetic");
        ShellHarness.PumpUntil(() => messages.Current is not null);
        var snackbar = messages.Current!;
        Assert.Multiple(() =>
        {
            Assert.That(snackbar.Text, Is.EqualTo(DownloadTexts.Reason(DownloadReason.Bandcamp)));
            Assert.That(snackbar.ActionLabel, Is.EqualTo(PocketMusic.Search.OnlineSearchTexts.ModeFindAndDownload));
        });
        Assert.That(await h.Store.GetAllAsync(), Is.Empty);
        messages.Activate(snackbar);
        Assert.That(shell.Shell.SelectedTab.Id, Is.EqualTo(TabId.Search));
    }

    [AvaloniaTest]
    public async Task SharingTwoCollectedTracksAfterClearingHistoryOpensBothWithoutNewJobs()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var first = await h.EnqueueTrackAsync("a", "First");
        var second = await h.EnqueueTrackAsync("b", "Second");
        await h.RunAsync();
        var tracks = new[] { (await h.JobAsync(first)).TrackId!.Value, (await h.JobAsync(second)).TrackId!.Value };
        await h.Coordinator.ClearDoneAsync();

        var nav = new Navigator();
        using var services = new ServiceCollection().AddSingleton<INavigator>(nav).BuildServiceProvider();
        using var messages = new DesignSystem.SnackbarQueue(h.Library.Time, new DesignBehaviorTests.Timeout());
        await new Downloads.LinkIntake(h.Coordinator, messages, services).ReceiveAsync("https://youtu.be/a https://youtu.be/b");
        ShellHarness.PumpUntil(() => messages.Current is not null);
        var snackbar = messages.Current!;
        Assert.That(snackbar.Text, Is.EqualTo("Уже в коллекции"));
        messages.Activate(snackbar);
        Assert.That(((RecentlyAddedRef)nav.Opened.Single()).TrackIds, Is.EqualTo(tracks));
        Assert.That(await h.Store.GetAllAsync(), Is.Empty);
        Assert.That(h.Work.Scheduled, Is.Empty);

        var fallback = await h.Coordinator.EnqueueAsync(DownloadLinks.Parse("https://youtu.be/b")!.Request(true));
        Assert.That((await h.JobAsync(fallback)).Title, Is.EqualTo("Second"));
    }

    [AvaloniaTest]
    public async Task AlbumWaitingForAChoice_OpensTheChoiceOfItsTrack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (album, _) = await h.Store.EnqueueAsync(DownloadHarness.Album("A", "Группа крови", "Раз", "Два"));
        var second = (await h.ChildrenAsync(album))[1].Id;
        await h.Store.ApplyAsync(second, DownloadTrigger.NeedsChoice);
        using var model = Model(h, new Navigator());
        await model.RefreshAsync();
        DownloadRowModel? asked = null;
        model.ChoiceRequested += row => asked = row;

        await model.ExecuteAsync(model.Rows[album], DownloadAction.ChooseVersion);

        Assert.Multiple(() =>
        {
            Assert.That(asked?.Id, Is.EqualTo(second));
            Assert.That(model.Rows.ContainsKey(second), Is.True, "the track that needs the choice is listed on its own");
        });
    }

    [AvaloniaTest]
    public async Task EnablingTheSourceOfAJob_EnablesOnlyItsSourceAndItsJobGoesOn()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var youtube = await h.EnqueueTrackAsync("v1", "Кукушка");
        var (soundCloud, _) = await h.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track,
            new DownloadItem("SoundCloud", "161335611", "https://soundcloud.com/burial-uk-1/archangel", "Archangel", "Burial")));
        await h.Coordinator.SetYouTubeAsync(false);
        await h.Coordinator.SetSoundCloudAsync(false);
        Assert.That((await h.JobAsync(soundCloud)).Reason, Is.EqualTo(DownloadReason.SourceDisabled));
        using var model = Model(h, new Navigator());
        await model.RefreshAsync();

        await model.ExecuteAsync(model.Rows[soundCloud], DownloadAction.EnableSource);

        var resumed = await h.JobAsync(soundCloud);
        var other = await h.JobAsync(youtube);
        Assert.That(h.Coordinator.SoundCloudEnabled, Is.True);
        Assert.That(h.Coordinator.YouTubeEnabled, Is.False, "the other source stays switched off");
        Assert.That(resumed.Reason, Is.Not.EqualTo(DownloadReason.SourceDisabled), "the job of SoundCloud goes on");
        Assert.That(resumed.State, Is.Not.EqualTo(DownloadState.WaitingForUser));
        Assert.That(other.Reason, Is.EqualTo(DownloadReason.SourceDisabled), "the job of YouTube still waits");
    }

    [AvaloniaTest]
    public async Task SignInAndFreeSpace_OpenTheirOwnPages()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.Store.ApplyAsync(id, DownloadTrigger.WaitForUser, DownloadReason.SignInRequired);
        var navigator = new Navigator(target => target is not SourceSignInRef);
        using var model = Model(h, navigator);
        await model.RefreshAsync();

        await model.ExecuteAsync(model.Rows[id], DownloadAction.SignIn);
        await model.ExecuteAsync(model.Rows[id], DownloadAction.FreeSpace);

        Assert.That(navigator.Opened, Is.EqualTo(new NavRef[]
        {
            new SourceSignInRef("YouTubeMusic"), new SettingsExternalServicesRef(), new SettingsStorageRef(),
        }), "the sign-in of the source when there is one, else the external services; the storage settings for space");
    }

    [AvaloniaTest]
    public async Task OpenImportedTrack_OpensItsAlbumAtTheTrack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var (id, _) = await h.Store.EnqueueAsync(new DownloadRequest(DownloadKind.Track, DownloadHarness.Item("v1", "Кукушка", album: "Группа крови")));
        await h.RunAsync();
        var job = await h.JobAsync(id);
        var release = await h.Store.ReleaseOfAsync(job.TrackId!.Value);
        var navigator = new Navigator();
        using var model = Model(h, navigator);
        await model.RefreshAsync();

        await model.ExecuteAsync(model.Rows[id], DownloadAction.Open);

        Assert.Multiple(() =>
        {
            Assert.That(release, Is.Not.Null);
            Assert.That(navigator.Opened, Is.EqualTo(new NavRef[] { new AlbumRef(release!.Value, job.TrackId) }));
        });
    }

    [AvaloniaTest]
    public async Task ImportedRow_ShowsTheCoverOfItsTrack()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.RunAsync();
        var second = await h.EnqueueTrackAsync("v2", "Second");
        var third = await h.EnqueueTrackAsync("v3", "Third");
        await h.RunAsync();
        var covers = new Covers();
        using var model = Model(h, new Navigator(), covers);
        await model.RefreshAsync();
        Assert.That(covers.Reads, Is.Zero);

        var rows = new StackPanel { Children = { new DownloadRowView(model.Rows[id]), new DownloadRowView(model.Rows[second]) } };
        var window = new Window { Content = rows };
        window.Show();
        try
        {
            ShellHarness.PumpUntil(() => model.Rows[id].Cover != null && model.Rows[second].Cover != null);
            var first = (CoverImage)model.Rows[id].Cover!;
            var other = (CoverImage)model.Rows[second].Cover!;
            Assert.That(covers.Reads, Is.EqualTo(1));
            Assert.That(model.Rows[third].Cover, Is.Null);
            rows.Children.RemoveAt(0);
            Assert.That(first.IsReleased, Is.False, "a row that comes back finds its cover");
            rows.Children.Insert(0, new DownloadRowView(model.Rows[id]));
            Assert.That(model.Rows[id].Cover, Is.SameAs(first));
            Assert.That(covers.Reads, Is.EqualTo(1));
            rows.Children.RemoveAt(0);
            model.RowCovers.ReleaseResting();
            Assert.That(first.IsReleased, Is.True);
            Assert.That(other.IsReleased, Is.False);
            model.Dispose();
            Assert.That(other.IsReleased, Is.True);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ARemovedDownloadDisposesItsLateCoverEvenWhileTheOldViewIsAttached()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.RunAsync();
        var covers = new Covers { Pending = new() };
        using var model = Model(h, new Navigator(), covers);
        await model.RefreshAsync();
        var row = model.Rows[id];
        var window = new Window { Content = new DownloadRowView(row) };
        window.Show();
        try
        {
            ShellHarness.PumpUntil(() => covers.Reads > 0);
            await h.Store.RemoveAsync([id]);
            await model.RefreshAsync();
            Assert.That(model.Rows.ContainsKey(id), Is.False);
            using var bitmap = new WriteableBitmap(new PixelSize(4, 4), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            covers.Pending.SetResult(bitmap);
            ShellHarness.PumpUntil(() => IsDisposed(bitmap));
            Assert.That(IsDisposed(bitmap), Is.True);
            Assert.That(row.Cover, Is.Null);
        }
        finally { window.Close(); }

        static bool IsDisposed(Bitmap bitmap)
        {
            try { _ = bitmap.Size; return false; }
            catch (ObjectDisposedException) { return true; }
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ImportedRowUpdatesItsPlaceholderWhenArtworkArrivesForTheSameTrack(bool withSwaps)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.RunAsync();
        var track = (await h.JobAsync(id)).TrackId!.Value;
        var covers = new Covers { Hash = null };
        using var model = Model(h, new Navigator(), covers, withSwaps ? h.Safety.Swaps() : null);
        await model.RefreshAsync();
        var row = model.Rows[id];
        var window = new Window { Content = new DownloadRowView(row) };
        window.Show();
        try
        {
            ShellHarness.PumpUntil(() => covers.Reads > 0);
            Assert.That(row.Cover, Is.Null);
            covers.Hash = "repaired";
            h.Library.Events.Raise(new LibraryChange([track], LibraryChangeKind.Updated));
            ShellHarness.PumpUntil(() => row.Cover is not null);
            Assert.That(model.Rows[id], Is.SameAs(row));
            Assert.That(row.Cover, Is.Not.Null);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ARowThatWasOffTheScreenWhileItsCoverChanged_ComesBackWithTheNewOne(bool leavesWhileReading)
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.RunAsync();
        var track = (await h.JobAsync(id)).TrackId!.Value;
        var covers = new Covers();
        using var model = Model(h, new Navigator(), covers);
        await model.RefreshAsync();
        var row = model.Rows[id];
        var rows = new StackPanel { Children = { new DownloadRowView(row) } };
        var window = new Window { Content = rows };
        window.Show();
        try
        {
            ShellHarness.PumpUntil(() => row.Cover is not null);
            var old = (CoverImage)row.Cover!;
            Assert.That(Width(), Is.EqualTo("abc".Length));
            var change = new LibraryChange([track], LibraryChangeKind.Updated);
            covers.Hash = "changed";
            if (leavesWhileReading)
            {
                covers.Pending = new();
                h.Library.Events.Raise(change);
                ShellHarness.PumpUntil(() => covers.Reads == 2);
                rows.Children.Clear();
                covers.Pending.SetResult(null);
                covers.Pending = null;
            }
            else
            {
                rows.Children.Clear();
                h.Library.Events.Raise(change);
            }

            rows.Children.Add(new DownloadRowView(row));
            ShellHarness.PumpUntil(() => Width() == "changed".Length);
            Assert.That(Width(), Is.EqualTo("changed".Length));
            Assert.That(old.IsReleased, Is.True);
        }
        finally { window.Close(); }

        int? Width() => (row.Cover as CoverImage)?.Bitmap?.PixelSize.Width;
    }

    [AvaloniaTest]
    public async Task ACoverThatCouldNotBeReadAgain_LeavesTheRowTheOneItHad()
    {
        await using var h = await DownloadHarness.CreateAsync();
        var id = await h.EnqueueTrackAsync("v1", "Кукушка");
        await h.RunAsync();
        var track = (await h.JobAsync(id)).TrackId!.Value;
        var covers = new Covers();
        using var model = Model(h, new Navigator(), covers);
        await model.RefreshAsync();
        var row = model.Rows[id];
        var rows = new StackPanel { Children = { new DownloadRowView(row) } };
        var window = new Window { Content = rows };
        window.Show();
        try
        {
            ShellHarness.PumpUntil(() => row.Cover is not null);
            var kept = (CoverImage)row.Cover!;
            covers.Pending = new();
            covers.Pending.SetException(new IOException("test"));
            h.Library.Events.Raise(new LibraryChange([track], LibraryChangeKind.Updated));
            ShellHarness.PumpUntil(() => covers.Reads == 2);

            rows.Children.Clear();
            Assert.That(kept.IsReleased, Is.False);
            rows.Children.Add(new DownloadRowView(row));
            ShellHarness.PumpUntil(() => covers.Reads == 3);

            Assert.That(covers.Reads, Is.EqualTo(3), "the cover is asked for again");
            Assert.That(row.Cover, Is.SameAs(kept));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public async Task ThePictureOfADiscography_IsSoughtAmongTheJobsOfTheMomentItWasAskedFor()
    {
        await using var h = await DownloadHarness.CreateAsync();
        using var model = Model(h, new Navigator());
        var row = new DownloadRowModel(model);
        row.Update(new DownloadJob { Id = 1, Kind = DownloadKind.Discography, Title = "Группа" }, null, false, false, 0, false);
        ((IObservedRow)row).Attach();
        int? asked = null;
        using var covers = new DownloadRowCovers(null, new Dictionary<long, DownloadRowModel> { [1] = row }, _ =>
        {
            asked = Environment.CurrentManagedThreadId;
            return () => null;
        }, Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        covers.Enter(row);
        ShellHarness.PumpUntil(() => asked is not null);

        Assert.That(asked, Is.EqualTo(Environment.CurrentManagedThreadId), "the jobs are taken where they change");
    }

    [Test]
    public void Notification_CountsOnlyTheJobsOfTheRun()
    {
        var start = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);
        DownloadJob Track(long id, DownloadState state, DateTimeOffset? finished = null) =>
            new() { Id = id, Kind = DownloadKind.Track, Title = "Т" + id, State = state, FinishedAt = finished };

        var jobs = new[]
        {
            Track(1, DownloadState.Downloading),
            Track(2, DownloadState.Paused),
            Track(3, DownloadState.WaitingForUser),
            Track(4, DownloadState.Imported, start.AddDays(-1)),
            Track(5, DownloadState.Imported, start.AddMinutes(5)),
        };

        Assert.Multiple(() =>
        {
            Assert.That(DownloadTexts.Notification(jobs, start), Does.StartWith("Загрузки: 1/2"),
                "the one being downloaded and the one finished in this run; not the paused, the waiting or the earlier one");
            Assert.That(DownloadTexts.Notification([Track(2, DownloadState.Paused), Track(5, DownloadState.Imported, start.AddMinutes(5))], start), Is.Null);
        });
    }
}
