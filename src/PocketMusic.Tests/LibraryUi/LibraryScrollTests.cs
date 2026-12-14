using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Library;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;
using AlbumCard = PocketMusic.DesignSystem.Controls.AlbumCard;
using TrackRow = PocketMusic.DesignSystem.Controls.TrackRow;
using ItemRow = PocketMusic.DesignSystem.Controls.ItemRow;

namespace PocketMusic.Tests.LibraryUi;

public sealed partial class LibraryScreenTests
{
    private sealed class CoverReads(Func<string?, Task<Bitmap?>>? read = null) : ITrackInfoSource
    {
        public ConcurrentQueue<(string? Hash, bool OnUi)> Calls { get; } = new();

        public Task<IReadOnlyDictionary<long, PlaybackTrack>> GetTracksAsync(IReadOnlyList<long> trackIds)
            => throw new NotSupportedException();

        public Task<Bitmap?> LoadCoverAsync(string? artworkHash, int size)
        {
            Calls.Enqueue((artworkHash, Dispatcher.UIThread.CheckAccess()));
            return read?.Invoke(artworkHash) ?? Task.FromResult<Bitmap?>(null);
        }
    }

    [AvaloniaTest]
    public async Task AlbumPlaybackReadsTheWholeSelectionInOneTrackQuery()
    {
        await using var h = Start();
        Rendered(h, "Недавно добавлено");
        ShellHarness.RunUntil(() => Screen(h).Quiet);
        var spec = new ListSpec(Section.Albums, new(ListSort.Year, Descending: true));
        var expected = new List<long>();
        foreach (var id in await actions.Catalogue.List(spec).IdsAsync())
            expected.AddRange(await actions.Catalogue.List(LibraryScreenModel.Contents(new AlbumRef(id))).IdsAsync(true));
        var reads = new ConcurrentQueue<string>();
        using (var reader = h.Library.Database.OpenConnection())
        {
            SQLitePCL.raw.sqlite3_trace(reader.Handle, (object _, string sql) =>
            {
                if (sql.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) ||
                    sql.TrimStart().StartsWith("WITH", StringComparison.OrdinalIgnoreCase)) reads.Enqueue(sql);
            }, null);
        }
        Assert.That(await actions.PlayAsync(spec, "Albums"), Is.True);
        Assert.That(h.Playback.LastContext!.TrackIds, Is.EqualTo(expected));
        Assert.That(reads.Count, Is.EqualTo(2), "one read for album IDs and one for all their tracks");
    }

    [AvaloniaTest]
    public async Task AddingAPlaylistKeepsTheOverviewShelfAttached()
    {
        await using var h = Start(height: 1100, arrange: shell => shell.Library.Writer.ExecuteAsync(c => c.Execute(
            "INSERT INTO playlist(id,name,name_norm) VALUES (10,'Night','night')")).GetAwaiter().GetResult());
        Rendered(h, "Night");
        var page = Screen(h);
        ShellHarness.RunUntil(() => page.Quiet);
        var shelf = Find<DesignSystem.Controls.Shelf>(page, _ => true)!;
        var detached = false;
        shelf.DetachedFromVisualTree += (_, _) => detached = true;
        await actions.Playlists.CreateAsync("Day", [1]);
        Refreshed(h, "Day");
        Assert.That(detached, Is.False);
    }

    [AvaloniaTest]
    public async Task PlaylistCoverRefreshKeepsUnchangedRowsAndReadsTheNewFirstCover()
    {
        var covers = new CoverReads();
        await using var h = Start(12, artwork: covers, arrange: shell => shell.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO artwork(id,sha256,source_kind,source_path,mime)
                SELECT id,'art-'||id,'embedded','song','image/jpeg' FROM release;
            UPDATE release SET artwork_id=id;
            INSERT INTO playlist(id,name,name_norm) VALUES (10,'Night','night'),(11,'Day','day');
            INSERT INTO playlist_item(playlist_id,pos,track_id) VALUES(10,0,1),(10,1,2),(11,0,3);
            """)).GetAwaiter().GetResult());
        h.Click(Button(Screen(h), "Плейлисты"));
        Rendered(h, "Night");
        var screen = Screen(h);
        ItemRow Row(long id) => Find<ItemRow>(screen, r => r.Tag is ListRow row && row.Id == id)!;
        ShellHarness.RunUntil(() => Row(10) != null && Row(11) != null && screen.Quiet);
        var unchanged = Row(11);
        covers.Calls.Clear();
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE playlist_item SET pos=2 WHERE playlist_id=10 AND pos=0"));
        screen.RefreshCatalogue();
        ShellHarness.RunUntil(() => screen.Quiet);
        Assert.That(Row(11), Is.SameAs(unchanged));
        ShellHarness.PumpUntil(() => covers.Calls.Any(c => c.Hash == "art-2"));
        Assert.That(covers.Calls.Select(c => c.Hash), Does.Contain("art-2"));
    }

    [AvaloniaTest]
    public async Task ColdTrackPageReadsSqliteAndThumbnailsOffTheUiThread()
    {
        var covers = new CoverReads();
        await using var h = Start(450, artwork: covers, arrange: host => host.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO artwork(id,sha256,source_kind,source_path,mime) VALUES (1,'page-two','embedded','test.mp3','image/jpeg');
            UPDATE file SET artwork_id=1 WHERE id > 200;
            """)).GetAwaiter().GetResult());
        h.Click(Button(Screen(h), "Треки"));
        Rendered(h, "Song 000001");
        var list = Find<ListBox>(Screen(h), _ => true)!;
        var queries = new ConcurrentQueue<bool>();
        // Install the trace on the idle pooled reader that the next page will borrow.
        using (var reader = h.Library.Database.OpenConnection())
        {
            SQLitePCL.raw.sqlite3_trace(reader.Handle, (object _, string sql) =>
            {
                if (sql.Contains("OFFSET", StringComparison.OrdinalIgnoreCase))
                    queries.Enqueue(Dispatcher.UIThread.CheckAccess());
            }, null);
        }

        list.ScrollIntoView(260);
        Rendered(h, "Song 000261");
        ShellHarness.PumpUntil(() => covers.Calls.Any(c => c.Hash == "page-two"));
        Assert.That(queries, Is.Not.Empty);
        Assert.That(queries, Has.All.False);
        Assert.That(covers.Calls.Any(c => c.Hash == "page-two"), Is.True);
        Assert.That(covers.Calls.Any(c => c.OnUi), Is.False);
    }

    [AvaloniaTest]
    public async Task AlbumFlingReusesNumberedRowsAndStopsWithoutMovingThemBackwards()
    {
        var covers = new CoverReads();
        await using var h = Start(63, height: 640, artwork: covers, arrange: host => host.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO artwork(id,sha256,source_kind,source_path,mime) VALUES (1,'numbered-track','embedded','test.mp3','image/jpeg');
            UPDATE file SET artwork_id=1;
            UPDATE track SET disc_no=1;
            """)).GetAwaiter().GetResult());
        h.Navigator.Open(new AlbumRef(1));
        Rendered(h, "Album 1");
        var list = Find<ListBox>(Screen(h), _ => true)!;
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        list.ScrollIntoView(5);
        h.Pump();
        var rowsSeen = new Dictionary<TrackRow, long>();
        int rebindings = 0;
        for (int pass = 0; pass < 2; pass++)
        {
            int direction = pass == 0 ? 1 : -1;
            foreach (int step in Enumerable.Repeat(56, 22).Concat([48, 32, 16, 8, 4, 2, 1, 0]))
            {
                var before = list.GetVisualDescendants().OfType<TrackRow>().Where(r => r.Tag is ListRow)
                    .ToDictionary(r => ((ListRow)r.Tag!).Id, r => h.BoundsInWindow(r).Y);
                scroll.Offset = new(0, scroll.Offset.Y + direction * step);
                h.Pump();
                foreach (var row in list.GetVisualDescendants().OfType<TrackRow>().Where(r => r.IsEffectivelyVisible && r.Tag is ListRow))
                {
                    var id = ((ListRow)row.Tag!).Id;
                    if (before.TryGetValue(id, out var previous))
                    {
                        var moved = (previous - h.BoundsInWindow(row).Y) * direction;
                        Assert.That(moved, Is.InRange(-1d, step + 1d), $"Track {id}, step {step}");
                    }
                    if (rowsSeen.TryGetValue(row, out var old) && old != id) rebindings++;
                    rowsSeen[row] = id;
                }
            }
        }
        TestContext.Out.WriteLine($"Track controls observed: {rowsSeen.Count}, rebindings: {rebindings}.");
        Assert.That(rebindings, Is.Positive);
        Assert.That(covers.Calls.Any(c => c.Hash == "numbered-track"), Is.False);
    }

    [AvaloniaTest]
    public async Task AlbumCardsAreUsedAgainWithTheTextsAndTheCoversOfTheirOwnAlbums()
    {
        var covers = new CoverReads(hash => Task.FromResult<Bitmap?>(new RowBitmap()));
        await using var h = Start(300, height: 640, artwork: covers, arrange: host => host.Library.Writer.ExecuteAsync(c => c.Execute("""
            WITH RECURSIVE n(i) AS (SELECT 4 UNION ALL SELECT i+1 FROM n WHERE i<80)
            INSERT INTO release(id,title,title_norm,album_artist_id,date,created_at) SELECT i,'Album '||i,'album '||i,1,'2001',i FROM n;
            UPDATE track SET release_id=1+id%80;
            INSERT INTO artwork(id,sha256,source_kind,source_path,mime) SELECT id,'cover-'||id,'embedded','song','image/jpeg' FROM release WHERE id%2=0;
            UPDATE release SET artwork_id=id WHERE id%2=0;
            """)).GetAwaiter().GetResult());
        h.Click(Button(Screen(h), "Альбомы"));
        ShellHarness.PumpUntil(() => Cards().Any());
        var list = Find<ListBox>(Screen(h), _ => true)!;
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        var built = new HashSet<AlbumCard>();
        foreach (var y in new[] { 0, 700, 1600, 5000, 900, 0 })
        {
            scroll.Offset = new(0, y);
            h.Pump();
            var shown = Cards().ToList();
            Assert.That(shown, Is.Not.Empty);
            foreach (var card in shown)
            {
                built.Add(card);
                var row = (ListRow)card.Tag!;
                Assert.That(card.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text), Does.Contain(row.Title));
                Assert.That(Avalonia.Automation.AutomationProperties.GetName(card), Does.Contain(row.Title));
                Assert.That(card.Cover.Source is not null, Is.EqualTo(row.Id % 2 == 0), row.Title);
            }

            Assert.That(shown.Select(card => ((ListRow)card.Tag!).Id), Is.Unique);
        }

        Assert.That(built, Has.Count.LessThan(40), "a screen of cards and a few more serve the whole list");

        IEnumerable<AlbumCard> Cards() => Screen(h).GetVisualDescendants().OfType<AlbumCard>().Where(card => card.Tag is ListRow && card.IsEffectivelyVisible);
    }

    [AvaloniaTest]
    public async Task APressThatBeganOnOneTrackDoesNotEndOnTheNextOneInItsRow()
    {
        await using var h = Start(200, height: 640);
        h.Click(Button(Screen(h), "Треки"));
        Rendered(h, "Song 000003");
        var list = Find<ListBox>(Screen(h), _ => true)!;
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        var row = list.GetVisualDescendants().OfType<TrackRow>().First(shown => shown.IsEffectivelyVisible && ((ListRow)shown.Tag!).Title == "Song 000003");
        var point = h.BoundsInWindow(row).Center;
        var calls = h.Playback.Calls.Count;

        h.Window.MouseDown(point, MouseButton.Left);
        h.Pump();
        // The list shows other rows under the finger, as after a search that has just found something.
        scroll.Offset = new(0, 4000);
        h.Pump();
        h.Window.MouseUp(point, MouseButton.Left);
        h.Pump();

        Assert.That(h.Playback.Calls, Has.Count.EqualTo(calls));
    }

    private sealed class CoverFiles : LocalFileSystem
    {
        public ConcurrentQueue<bool> Reads { get; } = new();

        public override bool FileExists(string path)
        {
            Reads.Enqueue(Dispatcher.UIThread.CheckAccess());
            return base.FileExists(path);
        }
    }

    private static void Fling(Window window, Point point)
    {
        // The headless touch helpers render between samples. Capture their native input packets
        // and deliver one 80 ms swipe to the window so host render time does not set finger velocity.
        // Avalonia exposes the platform input hook and raw timestamp only in its runtime assembly.
        var platform = window.PlatformImpl!;
        var hook = typeof(Avalonia.Platform.ITopLevelImpl).GetProperty("Input")!;
        var input = (Action<RawInputEventArgs>)hook.GetValue(platform)!;
        var setTime = typeof(RawInputEventArgs).GetProperty("Timestamp")!.SetMethod!
            .CreateDelegate<Action<RawInputEventArgs, ulong>>();
        var touches = new List<RawInputEventArgs>();
        void Capture(RawInputEventArgs packet)
        {
            if (packet is RawTouchEventArgs) touches.Add(packet);
            else input(packet);
        }
        hook.SetValue(platform, (Action<RawInputEventArgs>)Capture);
        try
        {
            using var contact = window.TouchBegin(point);
            for (int move = 0; move < 5; move++)
            {
                point = point.WithY(point.Y - 16);
                window.TouchMove(contact, point);
            }
            window.TouchEnd(contact, point);
        }
        finally { hook.SetValue(platform, input); }

        Assert.That(touches, Has.Count.EqualTo(7));
        ulong start = (ulong)(Environment.TickCount64 - 80);
        for (int packet = 0; packet < touches.Count; packet++)
        {
            setTime(touches[packet], start + (ulong)Math.Min(packet * 16, 80));
            input(touches[packet]);
        }
    }

    [AvaloniaTest]
    [TestCase(Section.Albums)]
    [TestCase(Section.Artists)]
    [TestCase(Section.Playlists)]
    public async Task DetailPageTouchInertiaLeavesPlaybackRunning(Section section)
    {
        var files = new CoverFiles();
        var covers = new CoverReads();
        await using var h = Start(0, height: 640, files: files, artwork: covers, scrollProbe: new(() => true));
        // A detail header takes much of the first viewport. Leave enough tracks beyond it to exercise inertia away from the boundary.
        await UiCollection.Seed(h.Library, section == Section.Albums ? 210 : 105, 5);
        await h.Library.Writer.ExecuteAsync(c => c.Execute("""
            UPDATE release SET album_artist_id=1;
            INSERT INTO artwork(id,sha256,source_kind,source_path,mime)
            SELECT id,'cover-'||id,'embedded','song','image/jpeg' FROM release;
            UPDATE release SET artwork_id=id;
            """));
        h.StartAlbum();
        var playlist = await actions.Playlists.CreateAsync("Вечер", Enumerable.Range(1, 21).Select(i => (long)i).ToArray());
        await actions.Playlists.EditAsync(playlist, "Вечер", "", Path.Combine(h.Library.Root, "removed-cover.jpg"));
        h.Navigator.Open(section switch
        {
            Section.Albums => new AlbumRef(1),
            Section.Artists => new ArtistRef(1),
            Section.Playlists => new PlaylistRef(playlist),
            _ => throw new ArgumentOutOfRangeException(nameof(section)),
        });
        var list = Find<ListBox>(Screen(h), _ => true)!;
        ShellHarness.PumpUntil(() => list.Items.OfType<ListSlot>().Any(slot => slot.Spec?.Section == Section.Tracks));
        h.View.FinishTransitions();
        h.Pump();
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        var playbackCalls = h.Playback.Calls.ToArray();
        bool inertia = false, ended = false;
        list.AddHandler(InputElement.ScrollGestureInertiaStartingEvent, (_, _) => inertia = true, handledEventsToo: true);
        list.AddHandler(InputElement.ScrollGestureEndedEvent, (_, _) => ended = inertia, handledEventsToo: true);
        var bounds = h.BoundsInWindow(scroll);
        var point = bounds.Center;
        if (section == Section.Albums)
        {
            // Begin on a numbered track, below the album header's playback buttons.
            scroll.Offset = new Vector(0, scroll.Viewport.Height);
            // Render the new offset before checking a row. The previous viewport can still accept a hit.
            h.Pump();
            ShellHarness.RunUntil(() =>
            {
                var target = list.GetVisualDescendants().OfType<TrackRow>().FirstOrDefault(row => row.IsEffectivelyVisible &&
                    row.Tag is ListRow && h.BoundsInWindow(row).Center.Y > bounds.Center.Y && h.BoundsInWindow(row).Center.Y < bounds.Bottom);
                if (target is null) return false;
                point = h.BoundsInWindow(target).Center;
                var hit = h.Window.GetVisualsAt(point, v => v is InputElement { IsHitTestVisible: true }).FirstOrDefault();
                return hit is not null && (hit == target || target.IsVisualAncestorOf(hit));
            });
            Assert.That(scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y, Is.GreaterThan(scroll.Viewport.Height));
        }
        Fling(h.Window, point);
        var release = scroll.Offset.Y;
        var positions = new List<double>();
        scroll.ScrollChanged += (_, e) => { if (e.Source == scroll) positions.Add(scroll.Offset.Y); };
        for (var turn = 0; !ended && turn < 60; turn++)
            ShellHarness.Wait(TimeSpan.FromMilliseconds(100));
        Assert.That(inertia, Is.True, $"Inertia did not start after release at offset {release}.");
        Assert.That(ended, Is.True, "Inertia did not end.");
        var messages = h.Library.Log.Entries.Select(e => e.Message).ToList();
        var window = messages.Single(m => m.StartsWith("PMScroll window ", StringComparison.Ordinal));
        Assert.That(window, Does.Match(@"^PMScroll window \d+ \d+ \d+$"));
        TestContext.Out.WriteLine(window);
#if DEBUG
        TestContext.Out.WriteLine(messages.Single(m => m.StartsWith("Library inertia:", StringComparison.Ordinal)));
#endif
        Assert.That(scroll.Offset.Y, Is.GreaterThan(release));
        Assert.That(positions, Is.Ordered);
        var rest = scroll.Offset;
        ShellHarness.Wait(TimeSpan.FromMilliseconds(120));
        Assert.That(scroll.Offset, Is.EqualTo(rest));
        Assert.That(h.Playback.State.IsPlaying, Is.True);
        Assert.That(h.Playback.Calls, Is.EqualTo(playbackCalls));
        if (section == Section.Playlists) Assert.That(files.Reads, Is.Not.Empty);
        Assert.That(files.Reads, Has.All.False);
        Assert.That(covers.Calls.Any(c => c.OnUi), Is.False);
    }

    private sealed class RowBitmap() : WriteableBitmap(new PixelSize(4, 4), new Vector(96, 96),
        Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul)
    {
        public bool Released { get; private set; }

        public override void Dispose()
        {
            Released = true;
            base.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task ImportedPlaylistEntryOpensFindAndDownloadWithoutPlaying()
    {
        await using var h = Start(1, height: 1400);
        var playlist = await actions.Playlists.CreateAsync("Импорт", [1]);
        await h.Library.Writer.ExecuteAsync(c => c.Execute("""
            INSERT INTO playlist_item(playlist_id, pos, artist, title, video_id)
            VALUES(@playlist, 2, 'Nobody', 'Never Go Back', 'abcdefghijk')
            """, ("@playlist", playlist)));
        h.Navigator.Open(new PlaylistRef(playlist));
        Rendered(h, "Never Go Back");
        var screen = Screen(h);
        h.View.FinishTransitions();
        var track = Find<TrackRow>(screen, r => r.Model.Title == "Never Go Back")!;
        Assert.That(track.Model.UnavailableReason, Is.EqualTo(HistoryImportTexts.NotInCollection));
        var calls = h.Playback.Calls.ToArray();
        h.Click(track.GetVisualDescendants().OfType<Button>().First());
        Assert.That(Button(h.View.Sheets, HistoryImportTexts.FindOne), Is.Not.Null);
        Assert.That(h.Playback.Calls, Is.EqualTo(calls));
    }

    [AvaloniaTest]
    public async Task RebindingARowNeverShowsThePreviousCover_AndTheCoversGoWithTheList()
    {
        var oldRead = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newRead = new TaskCompletionSource<Bitmap?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var covers = new CoverReads(hash => hash == "old" ? oldRead.Task : newRead.Task);
        await using var h = Start(0, artwork: covers);
        var cell = new LibraryScreen.LibraryTrackCell(Screen(h));
        var spec = new ListSpec(Section.Tracks, new(ListSort.Name));
        cell.Show(new(1, "First", "", Section.Tracks, Cover: "old"), spec);
        var window = DesignTestApp.Show(cell);
        try
        {
            ShellHarness.PumpUntil(() => covers.Calls.Any(call => call.Hash == "old"));
            cell.Show(new(2, "Second", "", Section.Tracks, Cover: "new"), spec);
            var row = cell.Children.OfType<TrackRow>().Single();
            var latest = new RowBitmap();
            newRead.SetResult(latest);
            ShellHarness.PumpUntil(() => row.ArtworkSource != null);
            var late = new RowBitmap();
            oldRead.SetResult(late);
            h.Pump();
            Assert.That((row.ArtworkSource as CoverImage)?.Bitmap, Is.SameAs(latest));
            Assert.That(((ListRow)row.Tag!).Id, Is.EqualTo(2));
            cell.Park();
            Assert.That(row.ArtworkSource, Is.Null);
            cell.Show(new(2, "Second", "", Section.Tracks, Cover: "new"), spec);
            Assert.That((row.ArtworkSource as CoverImage)?.Bitmap, Is.SameAs(latest), "a cover seen lately is there at once");
            window.Content = null;
            h.Window.Content = null;
            Assert.That((late.Released, latest.Released), Is.EqualTo((true, true)));
        }
        finally { window.Close(); }
    }
}
