using PocketMusic.Tests.Library;
using Avalonia;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Core.Settings;
using PocketMusic.DesignSystem;
using PocketMusic.Player;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// A track of an album without a cover plays with the album's placeholder picture: in «Сейчас играет», in the accent and on the lock
/// screen; a cover the album gets later replaces it without a restart.
/// </summary>
public sealed class PlaybackPlaceholderTests
{
    private sealed class RedPalette : IArtworkPalette
    {
        public Task<ArtworkPalette> ReadAsync(string id, Func<Stream> open, CancellationToken token) =>
            Task.FromResult(new ArtworkPalette(new Swatch(new(1, 0, 0), 1)));
    }

    [AvaloniaTest]
    public async Task ATrackWithoutACoverPlaysWithItsAlbumPictureAndAccentUntilTheAlbumGetsACover()
    {
        await using var shell = ShellHarness.Create();
        var playback = shell.Playback;
        playback.Catalogue.WithArtwork = false;
        var events = new LibraryEvents();
        using var session = new PlaybackSession(playback, new MemoryTrackInfo(playback.Catalogue), playback.Clock, events);
        var application = new Application();
        var clock = new FakeTimeProvider();
        var settings = new SettingsStore(shell.Library.Writer, clock, shell.Library.Log.For<SettingsStore>());
        var theme = new ThemeService(application, settings, clock: clock);
        await theme.ApplyAsync(Appearance.Dark);
        PlaybackArtworkAccent.Observe(session, theme.Global, new RedPalette(), _ => Stream.Null, NullLogger.Instance);
        var brush = (ISolidColorBrush)((Avalonia.Controls.IResourceDictionary)application.Resources.ThemeDictionaries[Avalonia.Styling.ThemeVariant.Dark])["Accent"]!;
        uint Accent()
        {
            clock.Advance(TimeSpan.FromMilliseconds(400));
            Dispatcher.UIThread.RunJobs();
            return brush.Color.ToUInt32() & 0xffffff;
        }

        playback.StartAlbum();
        ShellHarness.PumpUntil(() => session.Cover is not null);
        var album = ArtworkPlaceholders.ForRelease(7);
        Assert.That(session.Current!.ArtworkHash, Is.Null);
        Assert.That(session.CoverPlaceholder, Is.EqualTo(album), "the picture of the track's album (release 7)");
        Assert.That(session.Cover!.Bitmap!.PixelSize, Is.EqualTo(new PixelSize(PlaceholderImages.FullPixels, PlaceholderImages.FullPixels)));
        Assert.That(Accent(), Is.EqualTo(AccentResolver.Resolve(ArtworkPlaceholders.Palette(album), true).Packed));

        // The next track of the same album keeps the same picture, and its bitmap is shared, not decoded again.
        var first = session.Cover;
        var decoded = first!.Bitmap;
        Assert.That(PlaceholderImages.TryGet(album, PlaceholderImages.FullPixels, out var shared) && ReferenceEquals(shared, decoded));
        playback.Engine.Next();
        ShellHarness.PumpUntil(() => !ReferenceEquals(session.Cover, first));
        Assert.That(session.CoverPlaceholder, Is.EqualTo(album));
        Assert.That(session.Cover!.Bitmap, Is.SameAs(decoded));
        ShellHarness.Wait(TimeSpan.FromMilliseconds(600));
        Assert.That(decoded!.PixelSize.Width, Is.EqualTo(PlaceholderImages.FullPixels), "releasing the old cover leaves the shared picture intact");

        // Identification found a cover: it replaces the picture, and the accent comes from the cover.
        playback.Catalogue.WithArtwork = true;
        var shown = session.Cover;
        events.Raise(new LibraryChange([session.Queue.Current!.TrackId], LibraryChangeKind.Updated));
        ShellHarness.PumpUntil(() => session.Current?.ArtworkHash is not null && !ReferenceEquals(session.Cover, shown));
        ShellHarness.PumpUntil(() => Accent() == AccentResolver.Resolve(new ArtworkPalette(new Swatch(new(1, 0, 0), 1)), true).Packed);
        Assert.That(session.CoverPlaceholder, Is.Null);
        Assert.That(session.Cover, Is.Not.Null);
        Assert.That(Accent(), Is.EqualTo(AccentResolver.Resolve(new ArtworkPalette(new Swatch(new(1, 0, 0), 1)), true).Packed));
    }

    [AvaloniaTest]
    public async Task NowPlayingAndTheMiniPlayerShowTheAlbumPictureAndItsBackdrop()
    {
        await using var shell = ShellHarness.Create();
        shell.Playback.Catalogue.WithArtwork = false;
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.PumpUntil(() => shell.Session.Cover is not null);
        shell.Pump();

        Assert.That(shell.Session.CoverPlaceholder, Is.EqualTo(ArtworkPlaceholders.ForRelease(7)));
        Assert.That(shell.Get<PocketMusic.DesignSystem.Controls.Artwork>("NowPlayingCover").Source, Is.SameAs(shell.Session.Cover));
        var backdrop = shell.Get<Avalonia.Controls.Image>("NowPlayingBackdrop");
        ShellHarness.RunUntil(() => backdrop.Source is Bitmap);
        using var expected = DesignSystem.Controls.BackgroundCache.BlurThumbnail(shell.Session.Cover!.Bitmap!);
        var actual = (Bitmap)backdrop.Source!;
        Assert.That(actual.PixelSize, Is.EqualTo(new PixelSize(96, 96)));
        Assert.That(backdrop.Effect, Is.Null);
        Assert.That(Encode(actual), Is.EqualTo(Encode(expected)), "the thumbnail comes from this album's picture");
        Assert.That(shell.Get<Avalonia.Controls.Border>("NowPlayingBackground").Background, Is.Null);
        var mini = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(shell.Get<MiniPlayerView>("MiniPlayer"))
            .OfType<PocketMusic.DesignSystem.Controls.Artwork>().Single();
        Assert.That(mini.Source, Is.Null, "the mini player draws the picture at its own size");
        Assert.That(mini.ShownFallback, Is.EqualTo(ArtworkPlaceholders.ForRelease(7)));
        ShellHarness.PumpUntil(() => mini.FallbackSource is not null);
        Assert.That(((Bitmap)mini.FallbackSource!).PixelSize.Width, Is.EqualTo(Core.Library.Artwork.ThumbnailSizes.Small));

        static byte[] Encode(Bitmap image)
        {
            using var png = new MemoryStream();
            image.Save(png, PngBitmapEncoderOptions.Default);
            return png.ToArray();
        }
    }

    [AvaloniaTest]
    public void ACoverThatArrivesWhileTheTrackIsFirstReadIsNotLost()
    {
        var playback = new CoordinatorPlayback(3);
        playback.Catalogue.WithArtwork = false;
        var gate = new TaskCompletionSource();
        var tracks = new GatedTrackInfo(playback.Catalogue) { Gate = gate };
        var events = new LibraryEvents();
        using var session = new PlaybackSession(playback, tracks, playback.Clock, events);

        // The first read of the track takes the facts from before the cover and stays open across the update.
        playback.StartAlbum();
        ShellHarness.PumpUntil(() => tracks.Reads >= 1);
        for (var i = 0; i < 20; i++)
            playback.RaiseState();
        Assert.That(tracks.Reads, Is.EqualTo(1), "state changes do not restart a pending track read");
        var current = playback.State.Queue.Current!.TrackId;
        playback.Catalogue.WithArtwork = true;
        events.Raise(new LibraryChange([current], LibraryChangeKind.Updated));
        ShellHarness.PumpUntil(() => session.Cover is not null);
        gate.SetResult();
        Settle();

        Assert.That(tracks.Reads, Is.EqualTo(2), "the update starts a fresh read of the current track");
        Assert.That(session.Current!.ArtworkHash, Is.EqualTo("art" + current), "the stale first read does not overwrite the new facts");
        Assert.That(session.CoverPlaceholder, Is.Null);
        Assert.That(session.Cover!.Bitmap!.PixelSize.Width, Is.EqualTo(4), "the album's cover, not its picture");
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void TheSameTrackIsRetriedAfterAFailedOrEmptyRead(bool throws)
    {
        var playback = new CoordinatorPlayback(1);
        var tracks = new GatedTrackInfo(playback.Catalogue) { ThrowFirstRead = throws, SkipFirstRead = !throws };
        using var log = new TestLog();
        using var session = new PlaybackSession(playback, tracks, playback.Clock, logger: log.For<PlaybackSession>());
        playback.StartAlbum();
        ShellHarness.PumpUntil(() => tracks.Reads == 1);
        Assert.That(session.Current, Is.Null);

        playback.RaiseState();
        ShellHarness.PumpUntil(() => session.Current is not null && session.Cover is not null);
        Assert.That(session.Title, Is.EqualTo("Трек 1"));
        Assert.That(tracks.Reads, Is.EqualTo(2));
        if (throws)
            Assert.That(log.Entries.Select(entry => entry.Message), Does.Contain("Could not read playback tracks."));
    }

    [AvaloniaTest]
    public void ATrackUpdateRetriesTheSameHashAfterTheThumbnailWasUnavailable()
    {
        var playback = new CoordinatorPlayback(1);
        playback.Catalogue.WithArtwork = true;
        var events = new LibraryEvents();
        var tracks = new GatedTrackInfo(playback.Catalogue) { SkipFirstCover = true };
        using var session = new PlaybackSession(playback, tracks, playback.Clock, events);
        playback.StartAlbum();
        ShellHarness.PumpUntil(() => session.CoverPlaceholder is not null);
        Assert.That(session.Current!.ArtworkHash, Is.EqualTo("art1"));
        Assert.That(tracks.CoverReads, Is.EqualTo(1));

        events.Raise(new LibraryChange([1], LibraryChangeKind.Updated));
        ShellHarness.PumpUntil(() => session.CoverPlaceholder is null);
        Assert.That(session.Cover, Is.Not.Null);
        Assert.That(tracks.CoverReads, Is.EqualTo(2));
    }

    [AvaloniaTest]
    public void APreviewHasNoCoverAndALibraryChangeDuringItWaitsForThePreviewToEnd()
    {
        var playback = new CoordinatorPlayback(3);
        playback.Catalogue.WithArtwork = false;
        var events = new LibraryEvents();
        var tracks = new GatedTrackInfo(playback.Catalogue);
        using var session = new PlaybackSession(playback, tracks, playback.Clock, events);
        Assert.That(session.Cover, Is.Null, "nothing plays, nothing is shown");
        playback.StartAlbum();
        ShellHarness.PumpUntil(() => session.CoverPlaceholder is not null);
        var queued = playback.State.Queue.Current!.TrackId;

        playback.Engine.StartPreview(new PreviewItem("YouTubeMusic:vid00000001", "https://stream.example/a",
            new Dictionary<string, string>(), "Creep", "Radiohead", 239_000));
        ShellHarness.PumpUntil(() => session.IsPreview);
        Settle();
        Assert.That(session.Cover, Is.Null, "a preview has no cover");
        Assert.That(session.CoverPlaceholder, Is.Null, "nor a picture");

        // The queued track gets a cover while the preview plays: nothing is reloaded behind the preview.
        playback.Catalogue.WithArtwork = true;
        var reads = tracks.Reads;
        events.Raise(new LibraryChange([queued], LibraryChangeKind.Updated));
        Settle();
        Assert.That(tracks.Reads, Is.EqualTo(reads), "the queued track is read again only when the preview ends");
        Assert.That(session.Cover, Is.Null);
        Assert.That(session.CoverPlaceholder, Is.Null);

        playback.Engine.EndPreview();
        ShellHarness.PumpUntil(() => session.Cover is not null);
        Settle();
        Assert.That(session.IsPreview, Is.False);
        Assert.That(session.CoverPlaceholder, Is.Null, "the queue comes back with the cover it got meanwhile");
        Assert.That(session.Current!.ArtworkHash, Is.EqualTo("art" + queued));
    }

    private static void Settle()
    {
        for (var i = 0; i < 50; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(2);
        }
    }

    /// <summary>
    /// Reads tracks as they are when the read starts; a gate holds the first read open.
    /// </summary>
    private sealed class GatedTrackInfo(CoordinatorPlayback.FakeCatalogue catalogue) : ITrackInfoSource
    {
        private readonly MemoryTrackInfo covers = new(catalogue);
        private int reads;
        private int gateTaken;

        public TaskCompletionSource? Gate { get; set; }

        public bool ThrowFirstRead { get; init; }
        public bool SkipFirstRead { get; init; }
        public bool SkipFirstCover { get; init; }

        public int Reads => Volatile.Read(ref reads);
        public int CoverReads { get; private set; }

        public async Task<IReadOnlyDictionary<long, PlaybackTrack>> GetTracksAsync(IReadOnlyList<long> trackIds)
        {
            var attempt = Interlocked.Increment(ref reads);
            if (attempt == 1 && ThrowFirstRead)
                throw new IOException("Track facts are temporarily unavailable.");
            if (attempt == 1 && SkipFirstRead)
                return new Dictionary<long, PlaybackTrack>();

            var read = catalogue.GetTracks(trackIds);
            if (Interlocked.Exchange(ref gateTaken, 1) == 0 && Gate is { } gate)
            {
                await gate.Task.ConfigureAwait(false);
            }

            return read;
        }

        public Task<Avalonia.Media.Imaging.Bitmap?> LoadCoverAsync(string? artworkHash, int size)
        {
            if (++CoverReads == 1 && SkipFirstCover)
                return Task.FromResult<Avalonia.Media.Imaging.Bitmap?>(null);
            return covers.LoadCoverAsync(artworkHash, size);
        }
    }
}

/// <summary>
/// The port that gives the MediaSession its picture, driven the way the Android player drives it: every item of a window asks for the
/// picture of its track.
/// </summary>
public sealed class MediaSessionArtworkTests
{
    private string folder = null!;

    [SetUp]
    public void SetUp()
    {
        folder = Path.Combine(Path.GetTempPath(), "pm-media-artwork-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(folder, recursive: true);

    /// <summary>
    /// What the Android player puts into the media items: the picture of each track of the window.
    /// </summary>
    private sealed class FakeMediaPlayer(MediaSessionArtwork artwork)
    {
        public List<(long TrackId, string Picture)> Items { get; } = [];

        public void SetWindow(IEnumerable<PlaybackTrack> tracks)
        {
            Items.Clear();
            foreach (var track in tracks)
            {
                var choice = artwork.For(track);
                Items.Add((track.TrackId, choice.ThumbnailPath ?? "placeholder:" + ArtworkPlaceholders.FileName(choice.Placeholder)));
            }
        }
    }

    [Test]
    public void ATrackWithoutACoverGetsThePlaceholderOfItsAlbumNotAnEmptyPicture()
    {
        var generation = 0L;
        var clock = new FakeTimeProvider();
        var artwork = new MediaSessionArtwork(hash => Path.Combine(folder, hash + "-160.jpg"), () => generation, clock);
        var player = new FakeMediaPlayer(artwork);
        File.WriteAllBytes(Path.Combine(folder, "cover-160.jpg"), [1]);

        player.SetWindow(
        [
            new PlaybackTrack(1, "С обложкой", "1", ReleaseId: 10, ArtworkHash: "cover"),
            new PlaybackTrack(2, "Без обложки", "2", ReleaseId: 11),
            new PlaybackTrack(3, "Тот же альбом", "3", ReleaseId: 11),
            new PlaybackTrack(4, "Без альбома", "4"),
        ]);

        Assert.That(player.Items[0].Picture, Is.EqualTo(Path.Combine(folder, "cover-160.jpg")));
        var album = "placeholder:" + ArtworkPlaceholders.FileName(ArtworkPlaceholders.ForRelease(11));
        Assert.That(player.Items[1].Picture, Is.EqualTo(album));
        Assert.That(player.Items[2].Picture, Is.EqualTo(album), "the tracks of one album share its picture");
        Assert.That(player.Items[3].Picture, Is.EqualTo("placeholder:" + ArtworkPlaceholders.FileName(ArtworkPlaceholders.ForTrack(4, null))));
    }

    [Test]
    public void AThumbnailStillRenderingShowsThePlaceholderAndIsPickedUpAfterTheRetryDelay()
    {
        var generation = 0L;
        var clock = new FakeTimeProvider();
        var lookups = 0;
        var artwork = new MediaSessionArtwork(hash => Path.Combine(folder, hash + "-160.jpg"), () => generation, clock,
            path => { lookups++; return File.Exists(path); });
        var player = new FakeMediaPlayer(artwork);
        var track = new PlaybackTrack(1, "Трек", "1", ReleaseId: 5, ArtworkHash: "late");
        var placeholder = "placeholder:" + ArtworkPlaceholders.FileName(ArtworkPlaceholders.ForRelease(5));

        player.SetWindow([track, track]);
        Assert.That(player.Items.Select(item => item.Picture), Is.All.EqualTo(placeholder));
        Assert.That(lookups, Is.EqualTo(1), "one look for the whole batch");

        File.WriteAllBytes(Path.Combine(folder, "late-160.jpg"), [1]);
        player.SetWindow([track]);
        Assert.That(player.Items[0].Picture, Is.EqualTo(placeholder), "not looked up again before the delay");
        clock.Advance(MediaSessionArtwork.RetryDelay);
        player.SetWindow([track]);
        Assert.That(player.Items[0].Picture, Is.EqualTo(Path.Combine(folder, "late-160.jpg")));

        // The thumbnail cache was cleared: the path is looked up afresh, and a missing file gives the placeholder again.
        File.Delete(Path.Combine(folder, "late-160.jpg"));
        generation++;
        player.SetWindow([track]);
        Assert.That(player.Items[0].Picture, Is.EqualTo(placeholder));
    }
}
