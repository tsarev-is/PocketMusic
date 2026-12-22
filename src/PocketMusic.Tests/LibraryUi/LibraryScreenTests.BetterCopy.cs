using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Microsoft.Extensions.DependencyInjection;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Search.Matching;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.LibraryUi;

/// <summary>
/// «Есть копия лучше: MP3 320» in the header of an album.
/// </summary>
public sealed partial class LibraryScreenTests
{
    [AvaloniaTest]
    [TestCase(1)]
    [TestCase(2)]
    public async Task TheAlbumTellsAboutItsBetterCopy_AndKeepsItsHeaderWhenItsCountsChange(double scale)
    {
        var files = new BetterCopyPresses();
        var original = App.Services;
        await using var h = OpenAlbum(scale);
        var offers = new AlbumQualityOffers(h.Library.Writer, h.Library.Time);
        using var provider = new ServiceCollection().AddSingleton(offers).AddSingleton<IAlbumFileActions>(files).BuildServiceProvider();
        App.Services = provider;
        try
        {
            h.Shell.HandleBack();
            h.View.FinishTransitions();
            h.Pump();
            h.Navigator.Open(new AlbumRef(1));
            Rendered(h, "Диск 1");
            h.View.FinishTransitions();
            h.Pump();
            Button? Better() => Find<Button>(Screen(h), b => b.Name == "AlbumBetterCopy");
            Assert.That(Better(), Is.Null);

            // The offer holds while the album is below «Достаточное качество».
            await h.Library.Writer.ExecuteAsync(c => c.Execute("""
                INSERT INTO provenance (file_id, source, fetched_at)
                SELECT tf.file_id, 'download', 1 FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE t.release_id = 1 AND tf.is_primary = 1;
                UPDATE file SET codec = 'opus', bitrate = 110
                WHERE id IN (SELECT tf.file_id FROM track_file tf JOIN track t ON t.id = tf.track_id WHERE t.release_id = 1);
                """));
            var due = (await offers.DueAsync(h.Library.Time.GetUtcNow(), QualityGoal.Standard, default)).Single(album => album.ReleaseId == 1);
            await offers.SaveAsync(due, asked: true, new QualityFacts("opus", 110), new CopyCandidate(new CandidateRef("Soulseek:x"), "Soulseek", new QualityFacts("mp3", 320)));
            Settled(h, () => Better() is not null, "the button of the better copy");
            var button = Better()!;
            var bounds = h.BoundsInWindow(button);
            Assert.Multiple(() =>
            {
                Assert.That(Find<TextBlock>(button, _ => true)!.Text, Is.EqualTo("Есть копия лучше: MP3 320"));
                Assert.That((bounds.Height >= 48, bounds.Left >= 0, bounds.Right <= h.Window.Width), Is.EqualTo((true, true, true)));
            });
            h.Click(button);
            Assert.That(files.Found, Is.EqualTo(new[] { 1L }));

            // A hidden track changes the counts of the header, not the header.
            var cover = Find<Artwork>(Screen(h), art => art.Width == 220)!;
            await h.Library.Commands.HideTracksAsync([4]);
            Settled(h, () => Find<TextBlock>(Screen(h), t => t.Text == "Скрыто: 1") is not null, "the hidden track");
            Assert.That((Better(), Find<Artwork>(Screen(h), art => art.Width == 220)), Is.EqualTo((button, cover)));

            await offers.RefuseAsync(1);
            Settled(h, () => Better() is null, "the refused copy");
        }
        finally
        {
            App.Services = original;
        }
    }

    private sealed class BetterCopyPresses : IAlbumFileActions
    {
        public List<long> Found { get; } = [];

        public void FindBetterCopy(long releaseId) => Found.Add(releaseId);

        public List<long> Completed { get; } = [];

        public void Complete(long releaseId) => Completed.Add(releaseId);

        public void EditTags(long releaseId)
        {
        }
    }
}
