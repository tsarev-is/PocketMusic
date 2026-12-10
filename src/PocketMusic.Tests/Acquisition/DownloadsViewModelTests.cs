using Avalonia;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using PocketMusic.Core.Acquisition;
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
        public Task<IReadOnlyDictionary<long, PlaybackTrack>> GetTracksAsync(IReadOnlyList<long> trackIds) =>
            Task.FromResult<IReadOnlyDictionary<long, PlaybackTrack>>(trackIds.ToDictionary(id => id, id => new PlaybackTrack(id, "Т", null, ArtworkHash: "abc")));

        public Task<Bitmap?> LoadCoverAsync(string? artworkHash, int size) =>
            Task.FromResult<Bitmap?>(new WriteableBitmap(new PixelSize(4, 4), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul));
    }

    private static DownloadsViewModel Model(DownloadHarness h, INavigator navigator, ITrackInfoSource? covers = null) =>
        new(h.Coordinator, navigator, h.Settings, h.Library.Storage, time: h.Library.Time, covers: covers);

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
        using var model = Model(h, new Navigator(), new Covers());

        await model.RefreshAsync();
        ShellHarness.PumpUntil(() => model.Rows[id].Cover is not null);

        Assert.That(model.Rows[id].Cover, Is.Not.Null);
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
