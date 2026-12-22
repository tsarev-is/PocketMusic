using Avalonia;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Playback;
using PocketMusic.Player;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Metadata;

/// <summary>
/// What the library learns about the track that plays (new tags, a cover an album got) reaches what the player shows.
/// </summary>
public sealed class PlaybackCoverRefreshTests
{
    private sealed class ChangingInfo : ITrackInfoSource
    {
        public string Title { get; set; } = "Old title";

        public string Hash { get; set; } = "old-hash";

        public List<string?> Requested { get; } = [];

        public Task<IReadOnlyDictionary<long, PlaybackTrack>> GetTracksAsync(IReadOnlyList<long> trackIds) =>
            Task.FromResult<IReadOnlyDictionary<long, PlaybackTrack>>(trackIds.ToDictionary(id => id, id => new PlaybackTrack(id, Title, null, null, "Artist", "Album", Hash, 1000)));

        public Task<Bitmap?> LoadCoverAsync(string? artworkHash, int size)
        {
            lock (Requested)
            {
                Requested.Add(artworkHash);
            }

            return Task.FromResult<Bitmap?>(new WriteableBitmap(new PixelSize(4, 4), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul));
        }
    }

    [AvaloniaTest]
    public void TheCurrentTrack_ShowsItsNewTagsAndItsNewCover_WithoutAChangeOfTrack()
    {
        var playback = new CoordinatorPlayback(3);
        playback.StartAlbum();
        var info = new ChangingInfo();
        var events = new LibraryEvents();
        using var session = new PlaybackSession(playback, info, playback.Clock, events);
        ShellHarness.PumpUntil(() => session.Cover is not null && session.Title == "Old title");
        var first = session.Cover;
        var changes = 0;
        session.PlayingChanged += () => changes++;

        // Identification gave the track its tags and the album a cover.
        info.Title = "New title";
        info.Hash = "new-hash";
        events.Raise(new LibraryChange([session.Queue.Current!.TrackId], LibraryChangeKind.Updated));
        ShellHarness.PumpUntil(() => session.Current?.ArtworkHash == "new-hash" && !ReferenceEquals(session.Cover, first));

        Assert.That(session.Title, Is.EqualTo("New title"));
        Assert.That(info.Requested, Is.EqualTo(new[] { "old-hash", "new-hash" }), "the cover of the new hash was loaded, not the cached one");
        Assert.That(changes, Is.Zero, "the track did not change");
    }

    [AvaloniaTest]
    public void AChangeOfAnotherTrack_LeavesTheShownCoverAlone()
    {
        var playback = new CoordinatorPlayback(3);
        playback.StartAlbum();
        var info = new ChangingInfo();
        var events = new LibraryEvents();
        using var session = new PlaybackSession(playback, info, playback.Clock, events);
        ShellHarness.PumpUntil(() => session.Cover is not null);
        var first = session.Cover;

        events.Raise(new LibraryChange([999], LibraryChangeKind.Updated));

        Assert.That(session.Cover, Is.SameAs(first));
        Assert.That(info.Requested, Has.Count.EqualTo(1));
    }
}
