using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Acquisition.Discography;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.NetworkTracks;
using PocketMusic.Core.Sources;
using PocketMusic.NetworkTracks;
using PocketMusic.Player;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.LibraryUi;

/// <summary>
/// «Весь альбом» in the header of an album that has only some of its tracks.
/// </summary>
public sealed partial class LibraryScreenTests
{
    [AvaloniaTest]
    [TestCase(1)]
    [TestCase(2)]
    public async Task AnAlbumWithGapsOpensTheWholeAlbumOfTheNetwork(double scale)
    {
        var (files, songs, original) = (new BetterCopyPresses(), new AlbumSource(), App.Services);
        await using var h = OpenAlbum(scale);
        var albums = new SongAlbums(h.Library.Writer, new NetworkTrackStore(h.Library.Writer, h.Library.Time), songs, null, (_, _) => Task.FromResult(1), NullLogger<SongAlbums>.Instance);
        using var provider = new ServiceCollection().AddSingleton(new SongAlbumFlow(albums, h.Navigator, h.Snackbars, h.Library.Time, NullLogger<SongAlbumFlow>.Instance))
            .AddSingleton<IAlbumFileActions>(files).BuildServiceProvider();
        App.Services = provider;
        try
        {
            NavRef? opened = null;
            h.Navigator.Pages.Register<NetworkAlbumRef>(target =>
            {
                opened = target;
                return target;
            }, _ => new Panel());
            await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET disc_no = 1, track_no = (SELECT count(*) FROM track o WHERE o.release_id = 1 AND o.id <= track.id) WHERE release_id = 1"));
            void Reopen(string text)
            {
                h.Shell.HandleBack();
                h.View.FinishTransitions();
                h.Pump();
                h.Navigator.Open(new AlbumRef(1));
                Rendered(h, text);
                h.View.FinishTransitions();
                h.Pump();
            }

            Button? Whole() => Find<Button>(Screen(h), b => b.Name == "AlbumWhole");
            var (title, artist) = h.Library.Read(c => c.Query("""
                SELECT coalesce(t.title_override, r.title), (SELECT a.name FROM recording_credit rc JOIN artist a ON a.id = rc.artist_id WHERE rc.recording_id = r.id AND rc.role = 'primary' LIMIT 1)
                FROM track t JOIN recording r ON r.id = t.recording_id WHERE t.release_id = 1 ORDER BY t.track_no LIMIT 1
                """, r => (r.GetString(0), r.GetString(1))).Single());
            Reopen(title);
            Assert.That(Whole(), Is.Null, "nothing is missing");

            await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET track_no = track_no + 3 WHERE release_id = 1 AND track_no > 1"));
            Reopen(title);
            var button = Whole()!;
            var bounds = h.BoundsInWindow(button);
            Assert.That((AutomationProperties.GetName(button) ?? button.Content, bounds.Height >= 48, bounds.Left >= 0, bounds.Right <= h.Window.Width), Is.EqualTo(((object)"Весь альбом", true, true, true)));

            // Nobody knows the album: the catalog of MusicBrainz is asked, as «Дополнить альбом» does.
            h.Click(button);
            ShellHarness.PumpUntil(() => files.Completed.Count == 1);
            Assert.That((files.Completed.Single(), opened, songs.Asked.Single()), Is.EqualTo((1L, (NavRef?)null, artist + " " + title)));
            ShellHarness.PumpUntil(() => button.IsEnabled);

            songs.Gate = new();
            songs.Found = [new(RawKind.Track, "YouTubeMusic", "x", title, [artist], "The Album", 200_000, 1) { AlbumId = "MPREb_whole" }];
            h.Click(button);
            ShellHarness.PumpUntil(() => songs.Asked.Count == 2);
            Assert.That((button.IsEnabled, button.Content), Is.EqualTo((false, (object)"Ищем альбом…")));
            songs.Gate.SetResult();
            ShellHarness.PumpUntil(() => opened is not null);
            h.Pump();
            Assert.That(opened, Is.EqualTo(new NetworkAlbumRef("MPREb_whole", "The Album", artist, "YouTubeMusic")));
            Assert.That((button.IsEnabled, button.Content, h.Snackbars.Current), Is.EqualTo((true, (object)"Весь альбом", (PocketMusic.DesignSystem.SnackbarMessage?)null)));
        }
        finally
        {
            App.Services = original;
        }
    }
}
