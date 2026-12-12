using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Playback;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Core.Presentation;
using PocketMusic.Player;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Shell;

public sealed class PreviewCoverTests
{
    private static PreviewItem Item(string reference) =>
        new(reference, "https://stream.example/a", new Dictionary<string, string>(), "Creep", "Radiohead", 239_000);

    [AvaloniaTest]
    public async Task PreviewShowsTheCoverItsPageGaveAndAnotherCopyShowsNone()
    {
        var playback = new CoordinatorPlayback(3);
        playback.StartAlbum();
        using var session = new PlaybackSession(playback, new MemoryTrackInfo(playback.Catalogue), playback.Clock);

        session.SetPreviewCover("YouTubeMusic:creep", AudioFiles.Fixture("cover-blue.png"));
        await playback.StartPreview(Item("YouTubeMusic:creep"));
        ShellHarness.PumpUntil(() => session.Cover is not null);
        Assert.That(session.IsPreview, Is.True);
        Assert.That(session.Cover, Is.Not.Null);

        await playback.StartPreview(Item("YouTubeMusic:other"));
        ShellHarness.PumpUntil(() => session.Cover is null);
        Assert.That(session.Cover, Is.Null);
        await playback.EndPreview();
    }

    [AvaloniaTest]
    public async Task PreviewWithoutAQueueShowsItsPageCover()
    {
        var playback = new CoordinatorPlayback(3);
        using var session = new PlaybackSession(playback, new MemoryTrackInfo(playback.Catalogue), playback.Clock);

        session.SetPreviewCover("YouTubeMusic:creep", AudioFiles.Fixture("cover-blue.png"));
        await playback.StartPreview(Item("YouTubeMusic:creep"));
        ShellHarness.PumpUntil(() => session.Cover is not null);
        var first = session.Cover;
        var changes = new List<CoverImage?>();
        session.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(PlaybackSession.Cover))
                changes.Add(session.Cover);
        };
        Assert.That(session.Queue.Current, Is.Null);
        for (var i = 0; i < 20; i++)
            playback.RaiseState();
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.That(session.Cover, Is.SameAs(first));
        Assert.That(changes, Is.Empty);

        await playback.EndPreview();
        ShellHarness.PumpUntil(() => session.Cover is null);
        Assert.That(session.Cover, Is.Null);
    }

    [AvaloniaTest]
    public void BadgesStandApartFromTheTitle()
    {
        var row = new TrackRow { Model = new TrackRowModel("Creep", "Radiohead", "Pablo Honey", TimeSpan.FromSeconds(239), Badges: ["есть"]) };
        var window = DesignTestApp.Show(new StackPanel { Children = { row } });
        try
        {
            var badges = (StackPanel)row.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "есть").Parent!;
            Assert.That(badges.Margin.Left, Is.EqualTo(8));
            row.Model = new TrackRowModel("Creep", "Radiohead", "Pablo Honey", TimeSpan.FromSeconds(239));
            Assert.That(badges.Margin.Left, Is.Zero);
        }
        finally
        {
            window.Close();
        }
    }
}
