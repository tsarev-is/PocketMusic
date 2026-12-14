using System.IO.Compression;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Acquisition;
using PocketMusic.Core.DataSafety.Backup;
using PocketMusic.Core.DataSafety;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Favorites;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Library;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Recommendations.Signals;
using PocketMusic.Core.Recommendations.Taste;
using PocketMusic.Core.Sources.Imports;
using PocketMusic.Imports;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Discography;
using PocketMusic.Tests.Import;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Imports;

public sealed class HistoryImportReviewTests
{
    [Test]
    public async Task OpenPart_KeepsPlaylistAndWish_WhenAReusedImportIdIsDeleted()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        var first = await Apply(library, "one.json", Playlist("Morning", "Kept", "Song", "Missing", "Once"));
        var batch = library.Database.Read(c => c.Scalar<string>("SELECT import_batch FROM playlist WHERE name = 'Morning'"));
        var open = Path.Combine(library.Root, "open.db");
        PartBuilder.BuildDatabase(library.Database.Path, TableClass.Open, open);
        using (var part = new SqliteConnection("Data Source=" + open))
        {
            part.Open();
            Assert.Multiple(() =>
            {
                Assert.That(part.Scalar<long>("SELECT COUNT(*) FROM playlist"), Is.EqualTo(1));
                Assert.That(part.Scalar<string>("SELECT import_batch FROM playlist"), Is.EqualTo(batch));
                Assert.That(part.Scalar<long>("SELECT COUNT(*) FROM history_import"), Is.Zero);
            });
        }

        await library.Writer.ExecuteAsync(c => c.Execute("DELETE FROM history_import"));
        var second = await Apply(library, "two.json", Playlist("Evening", "Kept", "Song", "Missing", "Twice"));
        Assert.That(second, Is.EqualTo(first));
        await library.Service.DeleteAsync(second);

        var wish = (await library.Wishlist.ListAsync()).Single();
        Assert.That(wish.Title, Is.EqualTo("Once"));
        await library.Wishlist.RemoveAsync(wish.Id);
        Assert.That(await library.Wishlist.RestoreAsync(wish), Is.True);
        Assert.That((await library.Wishlist.ListAsync()).Single().ImportLabels, Is.EqualTo("Импорт из Spotify"));
        Assert.Multiple(() =>
        {
            Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM playlist WHERE name = 'Morning'")), Is.EqualTo(1));
            Assert.That(library.Database.Read(c => c.Scalar<string>("SELECT import_batch FROM playlist WHERE name = 'Morning'")), Is.EqualTo(batch));
            Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM playlist WHERE name = 'Evening'")), Is.Zero);
        });
    }

    [Test]
    public async Task PlaylistEdit_KeepsGreyRows_AndUndoRestoresImportOwnership()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        await Apply(library, "list.json", Playlist("Morning", "Kept", "Song", "Nobody", "Gone"));
        var playlists = new PlaylistService(library.Writer, TimeProvider.System);
        var id = library.Database.Read(c => c.Scalar<long>("SELECT id FROM playlist"));
        var batch = library.Database.Read(c => c.Scalar<string>("SELECT import_batch FROM playlist"));
        await playlists.MoveAsync(id, 1, 0);
        var afterMove = await playlists.ItemsAsync(id);
        Assert.That(afterMove.Count(item => item.Missing), Is.EqualTo(1));
        using (var undo = await playlists.RemoveAsync(id, [1]))
        {
            Assert.That((await playlists.ItemsAsync(id)).Any(item => item.Missing), Is.True);
            await undo.UndoAsync();
        }

        Assert.That((await playlists.ItemsAsync(id)).Any(item => item.Missing), Is.True);
        using (var undo = await playlists.DeleteAsync(id, library.Root))
        {
            Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM playlist")), Is.Zero);
            await undo.UndoAsync();
        }

        Assert.That(library.Database.Read(c => c.Scalar<string>("SELECT import_batch FROM playlist WHERE id = @id", ("@id", id))), Is.EqualTo(batch));
        var manual = await playlists.CreateAsync("Mine");
        Assert.That((await playlists.AddAsync(manual, [1])).Added, Is.EqualTo(1));
        Assert.That((await playlists.AddAsync(manual, [1])).Existing, Is.EqualTo(1));
    }

    [Test]
    public async Task DuplicatePlaylistRows_StayInOrder()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        await Apply(library, "dup.json", Playlist("Morning", "Kept", "Song", "Kept", "Song"));
        var tracks = library.Database.Read(c => c.Query("SELECT track_id FROM playlist_item ORDER BY pos", r => r.IsDBNull(0) ? 0 : r.GetInt64(0)));
        Assert.That(tracks, Is.EqualTo(new[] { 1L, 1L }));
    }

    [AvaloniaTest]
    public async Task RegisteredPage_PickButton_ReadsTheChosenFile()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        var path = library.File("morning.json", Playlist("Morning", "Kept", "Song"));
        var services = new ServiceCollection()
            .AddSingleton(library.Service)
            .AddSingleton<ILogger<HistoryImportViewModel>>(NullLogger<HistoryImportViewModel>.Instance)
            .AddSingleton<IHistoryFilePicker>(new FixedPicker(path, "morning.json"))
            .AddTransient<HistoryImportViewModel>()
            .BuildServiceProvider();
        var pages = new PageRegistry();
        HistoryImportPages.Register(pages, services);
        var page = pages.Create(new HistoryImportRef())!;
        var window = DesignTestApp.Show(page.GetOrCreateView());
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.That(ShellHarness.Find<TextBlock>(window, "ExportInstructions")!.Text, Does.Contain("Takeout"));
            ShellHarness.Find<Button>(window, "PickFile")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            var model = (HistoryImportViewModel)page.ViewModel;
            await Wait(() => model.Phase, HistoryImportPhase.Preview);
            Assert.That(ShellHarness.Find<TextBlock>(window, "ImportSummary")!.Text, Does.Contain("плейлист"));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task GrantedStreamIsReadOnceAndItsPrivateCopyIsRemoved([Values] bool shared)
    {
        await using var library = await HistoryLibrary.Create();
        var dirs = new PocketMusic.Core.Platform.AppDirectories(library.Root, library.Root, library.Root);
        var cache = new HistoryExportCache(dirs, new PocketMusic.Core.Platform.LocalFileSystem());
        var bytes = ZipBuilder.Create(("Playlist1.json", Encoding.UTF8.GetBytes(Playlist("Morning", "Somebody", "Missing"))));
        using var stream = new GateStream(bytes, canSeek: false);
        var file = await cache.CopyAsync(stream, "export", shared);
        Assert.That(file, Is.Not.Null);
        Assert.That(File.ReadAllBytes(file!), Is.EqualTo(bytes));
        var parsed = await library.Service.ReadAsync(file!, null, null, default, displayName: "export");
        Assert.That(parsed.Playlists.Single().Name, Is.EqualTo("Morning"));
        var model = new HistoryImportViewModel(library.Service);
        try
        {
            await model.OpenFileAsync(file!, deleteAfterRead: true, displayName: "export");
        }
        finally
        {
            await model.InitialPastRefresh;
        }

        Assert.That(File.Exists(file), Is.False);
    }

    [Test]
    public async Task FirstCopyRemovesOrphansAndKeepsCurrentExports()
    {
        await using var library = await HistoryLibrary.Create();
        var dirs = new PocketMusic.Core.Platform.AppDirectories(library.Root, library.Root, library.Root);
        var cache = new HistoryExportCache(dirs, new PocketMusic.Core.Platform.LocalFileSystem());
        var orphan = library.File("history-import/abandoned.csv", "old");
        var original = library.File("owner.csv", "artist,title");
        using var first = File.OpenRead(original);
        using var second = File.OpenRead(original);
        var copies = await Task.WhenAll(cache.CopyAsync(first, "one.csv", shared: false),
            cache.CopyAsync(second, "two.csv", shared: true));

        Assert.That(File.Exists(orphan), Is.False);
        Assert.That(copies.Distinct().Count(), Is.EqualTo(2));
        Assert.That(copies.All(File.Exists), Is.True);
        Assert.That(File.Exists(original), Is.True);
    }

    [AvaloniaTest]
    public async Task LeavingColumnSelectionDeletesTheCachedExport()
    {
        await using var library = await HistoryLibrary.Create();
        var stack = new TabStack(new ShellPage(new object(), _ => new Panel()));
        foreach (var popToRoot in new[] { false, true })
        {
            var model = new HistoryImportViewModel(library.Service);
            var path = library.File("shared.csv", "col1,col2\nKept,Song\n");
            stack.Push(new ShellPage(model, _ => new HistoryImportView(model)));
            await model.OpenFileAsync(path, deleteAfterRead: true);
            Dispatcher.UIThread.RunJobs();
            Assert.That(model.Phase, Is.EqualTo(HistoryImportPhase.Columns));
            Assert.That(File.Exists(path), Is.True);
            Assert.That(popToRoot ? stack.PopToRoot() : stack.Pop(), Is.True);
            Assert.That(File.Exists(path), Is.False);
        }
    }

    [Test]
    public void ShareIntake_SeparatesUrlView_TextLink_AndTextFile()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ShareIntake.IsHttpView(ShareIntake.View, "https"), Is.True);
            Assert.That(ShareIntake.IsPlainTextLink(ShareIntake.Send, "text/plain", hasStream: false), Is.True);
            Assert.That(ShareIntake.IsPlainTextLink(ShareIntake.Send, "text/plain", hasStream: true), Is.False);
            Assert.That(ShareIntake.LooksLikeExport("ID3"u8, "song.mp3"), Is.False);
            Assert.That(ShareIntake.LooksLikeExport("Kept,Song"u8, "list.csv"), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task OlderImport_Delete_RemovesOnlyThatBatch()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        var older = await Apply(library, "old.json", Playlist("Older", "Kept", "Song"));
        await Task.Delay(5);
        var newer = await Apply(library, "new.json", Playlist("Newer", "Kept", "Song"));
        var model = new HistoryImportViewModel(library.Service);
        await WaitPast(model);
        var window = DesignTestApp.Show(new HistoryImportView(model));
        try
        {
            Dispatcher.UIThread.RunJobs();
            var button = window.GetVisualDescendants().OfType<Button>().Single(candidate => candidate.Name == "DeleteImport" && Equals(candidate.Tag, older));
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            ShellHarness.Find<Button>(window, "ConfirmDelete")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 50 && library.Database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM playlist WHERE name = 'Older'")) > 0; i++)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }

            Assert.Multiple(() =>
            {
                Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM playlist WHERE name = 'Older'")), Is.Zero);
                Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM playlist WHERE name = 'Newer'")), Is.EqualTo(1));
                Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM history_import WHERE id = @id", ("@id", newer))), Is.EqualTo(1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task DoubleApply_AndAnAnswerAfterFreeze_WriteOneDecision()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Alpha", "Plain", duration: 180_000);
        await library.SeedAsync(2, "Alfa", "Plain", duration: 180_000);
        var model = new HistoryImportViewModel(library.Service);
        var path = library.File("review.json", """[{"endTime":"2024-06-01 12:00","artistName":"Alpha","trackName":"Plain","msPlayed":180000}]""");
        await model.OpenFileAsync(path);
        Dispatcher.UIThread.RunJobs();
        Assert.That(model.Phase, Is.EqualTo(HistoryImportPhase.Preview));
        model.Answer(HistoryMatcher.Key("Alpha", "Plain", null), true);
        var first = model.ImportAsync();
        model.Answer(HistoryMatcher.Key("Alpha", "Plain", null), false);
        var second = model.ImportAsync();
        await Task.WhenAll(first, second);
        Assert.Multiple(() =>
        {
            Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM history_import WHERE state = 'applied'")), Is.EqualTo(1));
            Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM play_event WHERE surface_type = 'import'")), Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task RestartDuringParsing_MarksTheOperation_AndCancelClearsIt()
    {
        await using var library = await HistoryLibrary.Create();
        var id = await library.Service.BeginParseAsync();
        await library.Service.RecoverInterruptedAsync();
        Assert.That(library.Database.Read(c => c.Scalar<string>("SELECT state FROM history_import WHERE id=@id", ("@id", id))), Is.EqualTo("running"));
        await library.NewSession().RecoverInterruptedAsync();
        Assert.That(library.Database.Read(c => c.Scalar<string>("SELECT state FROM history_import WHERE id = @id", ("@id", id))), Is.EqualTo("interrupted"));
        Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM playlist")), Is.Zero);

        var model = new HistoryImportViewModel(library.Service);
        var path = library.File("big.json", ListenArray(400));
        HistoryMatcher.BeforeConsider = () => model.CancelParse();
        try
        {
            await model.OpenFileAsync(path);
            Dispatcher.UIThread.RunJobs();
            Assert.That(model.Phase, Is.EqualTo(HistoryImportPhase.Intro));
            Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM history_import WHERE phase = 'parsing' AND state = 'running'")), Is.Zero);
        }
        finally
        {
            HistoryMatcher.BeforeConsider = null;
        }
    }

    [Test]
    public async Task JsonProgress_ArrivesBeforeEof()
    {
        var json = Encoding.UTF8.GetBytes(ListenArray(800));
        using var stream = new GateStream(json);
        var early = false;
        var progress = new SyncProgress(update => early |= update.Done is > 0 and < 800 && stream.Position < stream.Length);
        var parsed = await JsonExports.ReadAsync(stream, "StreamingHistory_music_0.json", json.Length, progress, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(early, Is.True);
            Assert.That(parsed.Listens, Has.Count.EqualTo(800));
        });

        await using var library = await HistoryLibrary.Create();
        var zip = library.Bytes("one.zip", ZipBuilder.Create(("StreamingHistory_music_0.json", json)));
        using var releaseReader = new ManualResetEventSlim();
        var signaled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var watched = Task.Run(() => ExportReader.ReadAsync(zip, null, new SyncProgress(update =>
        {
            if (update.Done is > 0 and < 800 && signaled.TrySetResult())
                releaseReader.Wait();
        }), CancellationToken.None));
        try
        {
            var winner = await Task.WhenAny(signaled.Task, watched).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.That(winner, Is.SameAs(signaled.Task));
            Assert.That(watched.IsCompleted, Is.False);
        }
        finally
        {
            releaseReader.Set();
            await watched;
        }

        Assert.That((await watched).Listens, Has.Count.EqualTo(800));
    }

    [AvaloniaTest]
    public async Task SharedCsv_UsesTheChosenColumns_AndKeepsTheFileUntilThen()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 210_000);
        var path = library.File("shared.csv", "note,length,song,who\nx,3:30,Song,Kept\n");
        var model = new HistoryImportViewModel(library.Service);
        var window = DesignTestApp.Show(new HistoryImportView(model));
        try
        {
            await model.OpenFileAsync(path, deleteAfterRead: true, displayName: "radio.csv");
            Dispatcher.UIThread.RunJobs();
            Assert.That(File.Exists(path), Is.True);
            var artist = ShellHarness.Find<ComboBox>(window, "ArtistColumn")!;
            var title = ShellHarness.Find<ComboBox>(window, "TitleColumn")!;
            Assert.That(artist.Items.Cast<object>().Select(item => item.ToString()), Is.EqualTo(new[] { "note", "length", "song", "who" }));
            artist.SelectedIndex = 3;
            title.SelectedIndex = 2;
            ShellHarness.Find<Button>(window, "ApplyColumns")!.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Wait(() => model.Phase, HistoryImportPhase.Preview);
            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(path), Is.False);
                Assert.That(ShellHarness.Find<TextBlock>(window, "ImportSummary")!.Text, Does.Contain("найдено"));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public async Task PathOnlyAndSameTitleVideos_DoNotShareAMatch()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Band", "Same", path: "/music/one.mp3", url: "https://www.youtube.com/watch?v=abcdefghijk");
        await library.SeedAsync(2, "Band", "Same", path: "/music/two.mp3", url: "https://www.youtube.com/watch?v=zzzzzzzzzzz");
        var m3u = library.File("paths.m3u", "one.mp3\ntwo.mp3\n");
        var parsed = await library.Service.ReadAsync(m3u, null, null, CancellationToken.None);
        var plan = await library.Service.PlanAsync(parsed);
        Assert.That(plan.Pairs.Select(pair => pair.TrackId), Is.EqualTo(new long?[] { 1, 2 }));

        var videos = library.File("videos.json", """
            [{"header":"YouTube Music","title":"Watched Same","titleUrl":"https://www.youtube.com/watch?v=abcdefghijk","time":"2024-01-02T00:00:00Z"},
             {"header":"YouTube Music","title":"Watched Same","titleUrl":"https://www.youtube.com/watch?v=zzzzzzzzzzz","time":"2024-01-03T00:00:00Z"}]
            """);
        var videoPlan = await library.Service.PlanAsync(await library.Service.ReadAsync(videos, null, null, CancellationToken.None));
        Assert.That(videoPlan.Pairs.Select(pair => pair.TrackId), Is.EqualTo(new long?[] { 1, 2 }));
    }

    [Test]
    public async Task SecondaryFileProvenance_AndAliasText_Match()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", path: "/music/primary.mp3", alias: "The Alias");
        await library.Writer.ExecuteAsync(c =>
        {
            c.Execute(
                "INSERT INTO file(id, path, size, mtime, container, codec, duration_ms, tags_read_at) VALUES (2, '/music/extra.mp3', 1, 1, 'mp3', 'mp3', 180000, 1)");
            c.Execute("INSERT INTO track_file(track_id, file_id, is_primary) VALUES (1, 2, 0)");
            c.Execute("INSERT INTO provenance(file_id, source, source_id, url, fetched_at) VALUES (1, 'download', 'yt:old', NULL, 1)");
            c.Execute(
                "INSERT INTO provenance(file_id, source, source_id, url, fetched_at) VALUES (2, 'download', 'yt:later', 'https://www.youtube.com/watch?v=abcdefghijk', 2)");
        });
        var path = library.File("alias.json", """
            [{"header":"YouTube Music","title":"Watched Other","titleUrl":"https://www.youtube.com/watch?v=abcdefghijk","time":"2024-01-02T00:00:00Z","subtitles":[{"name":"The Alias"}]}]
            """);
        var plan = await library.Service.PlanAsync(await library.Service.ReadAsync(path, null, null, CancellationToken.None));
        Assert.That(plan.Pairs.Single().TrackId, Is.EqualTo(1));
    }

    [Test]
    public async Task MixedTakeout_IgnoresUnrelatedCsv_AndEmptyOrUnknownFilesAreDistinct()
    {
        await using var library = await HistoryLibrary.Create();
        var zip = library.Bytes("takeout.zip", ZipBuilder.Create(
            ("Takeout/YouTube and YouTube Music/playlists/Morning.csv", Encoding.UTF8.GetBytes("Video ID\nabcdefghijk\n")),
            ("Takeout/YouTube and YouTube Music/playlists/subscriptions.csv", Encoding.UTF8.GetBytes("Channel Id,Channel\nUCabcdef,Nope\n")),
            ("Takeout/YouTube and YouTube Music/subscriptions/subs.csv", Encoding.UTF8.GetBytes("Channel,Name\nzzzzzzzzzzz,nope\n"))));
        var parsed = await library.Service.ReadAsync(zip, null, null, CancellationToken.None);
        var empty = await library.Service.ReadAsync(library.File("YourLibrary.json", """{"tracks":[]}"""), null, null, CancellationToken.None);
        var podcasts = await library.Service.ReadAsync(library.File("Streaming_History_Audio_0.json", """[{"ts":"2024-01-02T00:00:00Z","episode_name":"Show","ms_played":1}]"""), null, null, CancellationToken.None);
        var unknown = await library.Service.ReadAsync(library.File("notes.bin", "hello"), null, null, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(parsed.Playlists.Single().Tracks.Select(track => track.VideoId), Is.EqualTo(new[] { "abcdefghijk" }));
            Assert.That(empty.Problem, Is.EqualTo(ExportProblem.None));
            Assert.That(empty.Loved, Is.Empty);
            Assert.That(podcasts.Problem, Is.EqualTo(ExportProblem.None));
            Assert.That(podcasts.Listens, Is.Empty);
            Assert.That(unknown.Problem, Is.EqualTo(ExportProblem.Unrecognized));
        });
    }

    [Test]
    public async Task FavoritesSnapshot_FollowsHearts_AndTasteReadsImportWeight()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        var favorites = new FavoritesService(library.Writer, new ReactionSignalService(new FeedbackRepository(library.Writer), TimeProvider.System), new LibraryEvents());
        var log = new TestLog();
        var service = new HistoryImportService(library.Database, library.Writer, library.Network, log.For<HistoryImportService>(), library.Wishlist, favorites);
        await favorites.EnsureLoadedAsync();
        Assert.That(favorites.IsRecordingFavorite(1), Is.False);
        await Apply(service, library, "full.json", """[{"endTime":"2024-06-01 12:00","artistName":"Kept","trackName":"Song","msPlayed":180000}]""");
        await Apply(service, library, "skip.json", """[{"endTime":"2024-06-01 13:00","artistName":"Kept","trackName":"Song","msPlayed":1000}]""");
        await Apply(service, library, "takeout.json", """[{"header":"YouTube Music","title":"Watched Song","titleUrl":"https://music.youtube.com/watch?v=abcdefghijk","time":"2024-06-02T00:00:00Z","subtitles":[{"name":"Kept"}]}]""");
        var heart = await Apply(service, library, "heart.json", """{"tracks":[{"artist":"Kept","track":"Song"}]}""");
        Assert.That(favorites.IsRecordingFavorite(1), Is.True);
        var signals = library.Database.Read(c => TasteEvents.Read(c, 0)).Where(e => e.Kind != TasteSignalKind.Like).ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(signals.Select(e => (e.Kind, e.Factor)), Is.EqualTo(new[]
            {
                (TasteSignalKind.Finished, 1d), (TasteSignalKind.EarlySkipManual, 1d / 180), (TasteSignalKind.Finished, 0.5d),
            }));
            Assert.That(library.Database.Read(c => TasteEvents.CompletedListens(c, long.MaxValue)), Is.EqualTo(1.5));
            Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM listen_stats")), Is.Zero);
            Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT played_ms FROM play_event WHERE import_weight = 0.5")), Is.Zero);
        });
        await service.DeleteAsync(heart);
        Assert.That(favorites.IsRecordingFavorite(1), Is.False);
        favorites.Dispose();
    }

    [Test]
    public async Task InterruptedPlays_DoNotFillTheWishlist_AndCompletedPlaysDo()
    {
        await using var library = await HistoryLibrary.Create();
        var interrupted = """
            [{"ts":"2024-01-01T00:00:00Z","ms_played":1000,"reason_end":"fwdbtn","master_metadata_track_name":"Gone","master_metadata_album_artist_name":"Nobody"},
             {"ts":"2024-01-02T00:00:00Z","ms_played":1000,"reason_end":"unexpected-exit","master_metadata_track_name":"Gone","master_metadata_album_artist_name":"Nobody"},
             {"ts":"2024-01-03T00:00:00Z","ms_played":1000,"reason_end":"fwdbtn","master_metadata_track_name":"Gone","master_metadata_album_artist_name":"Nobody"}]
            """;
        var completed = """
            [{"ts":"2024-02-01T00:00:00Z","ms_played":180000,"reason_end":"trackdone","master_metadata_track_name":"Gone","master_metadata_album_artist_name":"Nobody"},
             {"ts":"2024-02-02T00:00:00Z","ms_played":180000,"reason_end":"trackdone","master_metadata_track_name":"Gone","master_metadata_album_artist_name":"Nobody"},
             {"ts":"2024-02-03T00:00:00Z","ms_played":180000,"reason_end":"endplay","master_metadata_track_name":"Gone","master_metadata_album_artist_name":"Nobody"}]
            """;
        await Apply(library, "Streaming_History_Audio_a.json", interrupted);
        Assert.That(await library.Wishlist.ListAsync(), Is.Empty);
        await Apply(library, "Streaming_History_Audio_b.json", completed);
        Assert.That((await library.Wishlist.ListAsync()).Single().Title, Is.EqualTo("Gone"));
    }

    [Test]
    public async Task PlaylistFindUsesTheSharedWishAndQueuesItsKnownVideo()
    {
        await using var rig = await DiscographyRig.CreateAsync();
        var library = rig.Work.Library;
        var service = new HistoryImportService(library.Database, library.Writer, new IdleImportNetworkFactory(),
            library.Log.For<HistoryImportService>(), rig.Wishlist);
        var path = Path.Combine(library.Root, "missing.json");
        await File.WriteAllTextAsync(path, Playlist("One", "Nobody", "Gone"));
        var result = await service.ApplyAsync(await service.PlanAsync(await service.ReadAsync(path, null, null, default)), ImportSwitches.Default);
        var before = (await rig.Wishlist.ListAsync(result.Id)).Single();
        var outcome = await rig.WishlistDownloads.FindPlaylistRecordingAsync("Nobody", "Gone", "abcdefghijk");
        Assert.That(outcome, Is.EqualTo(WishlistOutcome.Started));
        var after = (await rig.Wishlist.ListAsync()).Single();
        Assert.That((after.Id, after.SourceId, after.SearchState), Is.EqualTo((before.Id, "abcdefghijk", WishlistSearchState.Found)));
        Assert.That((await rig.Work.Store.GetAllAsync()).Single().SourceId, Is.EqualTo("abcdefghijk"));
    }

    [TestCase(true, WishlistOutcome.NoSource)]
    [TestCase(false, WishlistOutcome.Unavailable)]
    public async Task PlaylistFindReportsWhyNoCopyWasQueued(bool sourceEnabled, WishlistOutcome expected)
    {
        var notice = sourceEnabled ? OnlineSearchTexts.WishlistNoSource : OnlineSearchTexts.Unreachable;
        await using var rig = await DiscographyRig.CreateAsync();
        rig.Metadata.Services.SetEnabled(OutboundProvider.YouTubeMusic, sourceEnabled);
        rig.Metadata.Network.Route(uri => uri.AbsolutePath == "/youtubei/v1/search",
            _ => Metadata.FakeWeb.JsonAnswer("""{"contents":{"tabbedSearchResultsRenderer":{"tabs":[]}}}"""));
        var outcome = await rig.WishlistDownloads.FindPlaylistRecordingAsync("Unrelated artist", "Unrelated song", null);
        Assert.That(outcome, Is.EqualTo(expected));
        Assert.That(OnlineSearchTexts.WishlistNotice(outcome), Is.EqualTo(notice));
        Assert.That(await rig.Work.Store.GetAllAsync(), Is.Empty);
    }

    [Test]
    public async Task ManualSaveMovesAnImportedWishToTheTop()
    {
        await using var library = await HistoryLibrary.Create();
        var clock = new FakeTimeProvider();
        var store = new WishlistStore(library.Writer, clock);
        await library.Writer.ExecuteAsync(c => WishlistStore.AddImported(c, "batch", "Spotify",
            new("first", "Artist", "First", null, null, MatchBand.Missing, null, null, null, ""), clock.GetUtcNow().ToUnixTimeMilliseconds()));
        var imported = (await store.ListAsync()).Single();
        clock.Advance(TimeSpan.FromMinutes(1));
        var manual = new WishlistItem(0, "YouTubeMusic", "other", null, "Other", "Artist", null, null, default);
        await store.AddAsync(manual);
        Assert.That((await store.ListAsync()).First().Title, Is.EqualTo("Other"));

        clock.Advance(TimeSpan.FromMinutes(1));
        await store.AddAsync(manual with { SourceId = "first", Title = "First" });
        var wishes = await store.ListAsync();
        Assert.That(wishes, Has.Count.EqualTo(2));
        Assert.That((wishes[0].Id, wishes[0].CreatedAt, wishes[0].Origin, wishes[0].ImportLabels),
            Is.EqualTo((imported.Id, clock.GetUtcNow(), "search", "Spotify")));
    }

    [Test]
    public async Task ImportBatchKeysWithJsonPunctuationStayIndependent()
    {
        await using var library = await HistoryLibrary.Create();
        const string special = """batch.part[1]"q\z""";
        Task<bool> Add(string key, string label) => library.Writer.ExecuteAsync(c =>
            WishlistStore.AddImported(c, key, label, new("track", "Artist", "Track", null, null, MatchBand.Missing, null, null, null, ""), 1).Added);
        Assert.That(await Add("batch", "One"), Is.True);
        Assert.That(await Add(special, "Two"), Is.True);
        Assert.That(await Add(special, "Two"), Is.False);
        var item = (await library.Wishlist.ListAsync()).Single();
        Assert.That(item.ImportLabels.Split(" · "), Is.EquivalentTo(new[] { "One", "Two" }));

        await library.Writer.ExecuteAsync(c => WishlistStore.RemoveImport(c, special));
        Assert.That((await library.Wishlist.ListAsync()).Single().ImportLabels, Is.EqualTo("One"));
        await library.Writer.ExecuteAsync(c => WishlistStore.RemoveImport(c, "batch"));
        Assert.That(await library.Wishlist.ListAsync(), Is.Empty);
    }

    [Test]
    public async Task DeleteImportPreservesManualAndDiscographyWishesAndTheirSearchState()
    {
        await using var library = await HistoryLibrary.Create();
        var manual = new WishlistItem(0, "YouTubeMusic", "manual", null, "Before", "Somebody", null, null, default);
        await library.Wishlist.AddAsync(manual);
        var edition = EditionAndCandidateTests.Edition() with { Artist = "Somebody", Title = "Album" };
        await library.Wishlist.AddAsync(WishlistItem.ForEdition(edition));
        var before = (await library.Wishlist.ListAsync()).Single(w => w.SourceId == "manual");
        await library.Wishlist.SaveSearchAsync(before.Id, WishlistSearchState.Found, 2);
        var batch = await Apply(library, "list.json", Playlist("Morning", "Somebody", "Before", "Somebody", "After", "Somebody", "Album"));
        var imported = await library.Wishlist.ListAsync(batch);
        Assert.That(imported, Has.Count.EqualTo(3));
        Assert.That(imported.Single(w => w.Id == before.Id).ImportLabels, Is.EqualTo("Импорт из Spotify"));
        await library.Wishlist.AddAsync(manual with { SourceId = "later", Title = "After" });
        await library.Service.DeleteAsync(batch);
        var kept = await library.Wishlist.ListAsync();
        Assert.That(kept.Select(w => w.SourceId), Is.EquivalentTo(new[] { "manual", "later", edition.Id }));
        Assert.That(kept, Has.All.Property(nameof(WishlistItem.ImportLabels)).Empty);
        Assert.That(kept.Single(w => w.Id == before.Id).CopyCount, Is.EqualTo(2));
    }

    [Test]
    public async Task OverlappingWishlist_SurvivesEitherDelete()
    {
        await using var library = await HistoryLibrary.Create();
        var first = await Apply(library, "a.json", Playlist("One", "Nobody", "Gone"));
        var second = await Apply(library, "b.json", Playlist("Two", "Nobody", "Gone"));
        var row = (await library.Wishlist.ListAsync()).Single();
        Assert.That(row.ImportLabels, Does.Contain("Импорт из Spotify"));
        var secondCount = library.Database.Read(c => c.Scalar<long>("SELECT wishlist_count FROM history_import WHERE id = @id", ("@id", second)));
        Assert.That(secondCount, Is.EqualTo(1));
        await library.Service.DeleteAsync(second);
        Assert.That((await library.Wishlist.ListAsync()).Single().ImportLabels, Is.EqualTo("Импорт из Spotify"));
        await library.Service.DeleteAsync(first);
        Assert.That(await library.Wishlist.ListAsync(), Is.Empty);

        var later = await Apply(library, "c.json", Playlist("Three", "Nobody", "Gone"));
        var earlier = await Apply(library, "d.json", Playlist("Four", "Nobody", "Gone"));
        await library.Service.DeleteAsync(later);
        Assert.That(await library.Wishlist.ListAsync(), Has.Count.EqualTo(1));
        await library.Service.DeleteAsync(earlier);
        Assert.That(await library.Wishlist.ListAsync(), Is.Empty);
    }

    [Test]
    public async Task Summary_ShowsWhatWasAlreadyThere_AndStoresWhatWasWritten()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        await Apply(library, "first.json", """[{"endTime":"2024-06-01 12:00","artistName":"Kept","trackName":"Song","msPlayed":180000}]""");
        var second = library.File("second.json", """
            [{"endTime":"2024-06-01 12:00","artistName":"Kept","trackName":"Song","msPlayed":180000},
             {"endTime":"2024-07-01 12:00","artistName":"Kept","trackName":"Song","msPlayed":180000}]
            """);
        var secondPlan = await library.Service.PlanAsync(await library.Service.ReadAsync(second, null, null, CancellationToken.None));
        Assert.That(HistoryImportTexts.Summary(secondPlan.Numbers()), Does.Contain("уже в истории").And.Contain("прослушивание"));
        await library.Service.ApplyAsync(secondPlan, new ImportSwitches(true, true));
        Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT listen_count FROM history_import ORDER BY id DESC LIMIT 1")), Is.EqualTo(1));

        var playlist = library.File("again.json", Playlist("Morning", "Kept", "Song"));
        var written = await library.Service.ApplyAsync(await library.Service.PlanAsync(await library.Service.ReadAsync(playlist, null, null, CancellationToken.None)), new ImportSwitches(true, true));
        Assert.That(written.Interrupted, Is.False);
        Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT COUNT(*) FROM playlist")), Is.EqualTo(1));
        var packaged = Playlist("Morning", "Kept", "Song").Replace("\"trackName\"", "\"albumName\":\"Extra\",\"trackName\"", StringComparison.Ordinal);
        var duplicate = await library.Service.PlanAsync(await library.Service.ReadAsync(library.File("again-2.json", packaged), null, null, CancellationToken.None));
        Assert.That(HistoryImportTexts.Summary(duplicate.Numbers()), Is.EqualTo(HistoryImportTexts.AlreadyEverything));
        await library.Service.ApplyAsync(duplicate, new ImportSwitches(true, true));
        Assert.That(library.Database.Read(c => c.Scalar<long>("SELECT playlist_count FROM history_import ORDER BY id DESC LIMIT 1")), Is.Zero);
    }

    [AvaloniaTest]
    public async Task UnreadableFile_StaysOnAnError_WithThePicker()
    {
        await using var library = await HistoryLibrary.Create();
        var model = new HistoryImportViewModel(library.Service);
        var window = DesignTestApp.Show(new HistoryImportView(model));
        try
        {
            await model.OpenFileAsync(Path.Combine(library.Root, "missing.json"));
            Dispatcher.UIThread.RunJobs();
            Assert.Multiple(() =>
            {
                Assert.That(model.Phase, Is.EqualTo(HistoryImportPhase.Error));
                Assert.That(ShellHarness.Find<Button>(window, "PickFile")!.IsVisible, Is.True);
                Assert.That(ShellHarness.Find<TextBlock>(window, "ImportError")!.Text, Is.EqualTo(HistoryImportTexts.ReadFailed));
            });
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public async Task PickerProviderFailureShowsReadFailed()
    {
        await using var library = await HistoryLibrary.Create();
        var model = new HistoryImportViewModel(library.Service, picker: new RevokedPicker());
        await model.PickCommand.ExecuteAsync(null);
        await model.InitialPastRefresh;
        Dispatcher.UIThread.RunJobs();
        Assert.That((model.Phase, model.Message), Is.EqualTo((HistoryImportPhase.Error, HistoryImportTexts.ReadFailed)));
    }

    [Test]
    public async Task Schema19AppliesOnlyHistoryImportsAndPreservesSavedWishes()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var scripts = MigrationRunner.LoadEmbedded();
        var runner = new MigrationRunner(scripts.Where(m => m.Version <= 20));
        await new MigrationRunner(scripts.Where(m => m.Version <= 19)).ApplyAsync(connection, default);
        connection.Execute("""
            INSERT INTO external_item(id,source,source_id,title,artist,created_at,origin,search_state,copy_count)
            VALUES(42,'YouTubeMusic','old','Song','Artist',1,'search','Found',2),
                  (44,'YouTubeMusic','unknown','Unknown song',NULL,2,'search',NULL,0);
            INSERT INTO external_item(id,source,source_id,title,artist,created_at,kind,origin,edition_json)
            VALUES(43,'Edition','saved','Album','Artist',2,'release','discography','{"Id":"saved","Title":"Album"}');
            """);
        Assert.That(runner.GetPending(connection).Select(m => m.Version), Is.EqualTo(new[] { 20 }));
        await runner.ApplyAsync(connection, default);
        Assert.That(runner.GetPending(connection), Is.Empty);
        await new MigrationRunner().ApplyAsync(connection, default);
        Assert.That(connection.Scalar<long>("SELECT copy_count FROM external_item WHERE id=42 AND origin='search' AND search_state='Found'"), Is.EqualTo(2));
        Assert.That(connection.Scalar<string>("SELECT edition_json FROM external_item WHERE id=43 AND kind='release' AND origin='discography'"),
            Is.EqualTo("""{"Id":"saved","Title":"Album"}"""));
        Assert.That(connection.Scalar<long>("SELECT COUNT(*) FROM external_item WHERE id=44 AND artist IS NULL"), Is.EqualTo(1));
        var duplicate = Assert.Throws<SqliteException>(() => connection.Execute("""
            INSERT INTO external_item(source,source_id,title,created_at) VALUES('Edition','saved','Duplicate',3)
            """));
        Assert.That(duplicate!.SqliteExtendedErrorCode, Is.EqualTo(2067)); // SQLITE_CONSTRAINT_UNIQUE
    }

    [Test]
    public async Task UnsafeDirectory_RefusesTheArchive()
    {
        await using var library = await HistoryLibrary.Create();
        var entryName = ".." + "/secret/";
        var path = library.Bytes("dir.zip", ZipBuilder.Create((entryName, Array.Empty<byte>())));
        var parsed = await library.Service.ReadAsync(path, null, null, CancellationToken.None);
        Assert.That(parsed.Problem, Is.EqualTo(ExportProblem.Unsafe));
    }

    [Test]
    public async Task Csv_RejectsBadDates_AndKeepsDuration()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 210_000);
        var bad = library.File("bad.csv", "artist,title,time\nKept,Song,not-a-date\nKept,Song,still-bad\n");
        var parsed = await library.Service.ReadAsync(bad, null, null, CancellationToken.None);
        var timed = library.File("timed.csv", "artist,title,duration\nKept,Song,3:30\n");
        var withDuration = await library.Service.ReadAsync(timed, null, null, CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(parsed.UnrecognizedLines, Is.EqualTo(2));
            Assert.That(parsed.Listens, Is.Empty);
            Assert.That(withDuration.Playlists.Single().Tracks.Single().DurationMs, Is.EqualTo(210_000));
        });
        var plan = await library.Service.PlanAsync(withDuration);
        Assert.That(plan.Pairs.Single().TrackId, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task LargeReviewList_AcceptsOnlyTheVisibleRow()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        await library.SeedAsync(2, "Kept", "Song", duration: 180_000);
        var model = new HistoryImportViewModel(library.Service);
        var path = library.File("review.json", """[{"endTime":"2024-06-01 12:00","artistName":"Kept","trackName":"Song","msPlayed":180000}]""");
        var window = DesignTestApp.Show(new HistoryImportView(model));
        try
        {
            await model.OpenFileAsync(path);
            Dispatcher.UIThread.RunJobs();
            var real = model.Reviews[0];
            var rows = new List<HistoryReviewRow> { real };
            for (var i = 0; i < 80; i++)
            {
                rows.Add(new HistoryReviewRow("decoy-" + i, "Nobody — " + i, "Nope"));
            }

            model.Reviews = rows;
            Dispatcher.UIThread.RunJobs();
            var buttons = window.GetVisualDescendants().OfType<Button>().Where(button => button.Name == "ThisOne" && button.IsVisible).ToList();
            Assert.That(buttons, Has.Count.EqualTo(rows.Count));
            var review = ShellHarness.Find<ItemsControl>(window, "ReviewList")!;
            Assert.That(review.GetVisualAncestors().OfType<ScrollViewer>().Count(), Is.EqualTo(1));
            buttons[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await model.ImportAsync();
            var tracks = library.Database.Read(c => c.Query("SELECT track_id FROM play_event", r => r.GetInt64(0)));
            Assert.That(tracks, Has.Count.EqualTo(1));
            Assert.That(tracks[0], Is.AnyOf(1L, 2L));
            Assert.That(real.ExportLabel, Does.Contain("Song"));
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public async Task OutboundJournal_StaysEmptyAcrossParseMatchAndApply()
    {
        await using var library = await HistoryLibrary.Create();
        await library.SeedAsync(1, "Kept", "Song", duration: 180_000);
        var journal = new OutboundJournal(library.Writer, TimeProvider.System);
        var path = library.File("quiet.json", Playlist("Morning", "Kept", "Song"));
        var export = await library.Service.ReadAsync(path, null, null, CancellationToken.None);
        var plan = await library.Service.PlanAsync(export);
        await library.Service.ApplyAsync(plan, new ImportSwitches(true, true));
        Assert.That(await journal.ReadAsync(), Is.Empty);
        Assert.That(library.Network.Creations, Is.Zero);
    }

    private static async Task<long> Apply(HistoryLibrary library, string name, string body)
    {
        return await Apply(library.Service, library, name, body);
    }

    private static async Task<long> Apply(HistoryImportService service, HistoryLibrary library, string name, string body)
    {
        var path = library.File(name, body);
        var export = await service.ReadAsync(path, null, null, CancellationToken.None);
        var plan = await service.PlanAsync(export);
        var result = await service.ApplyAsync(plan, new ImportSwitches(true, true));
        return result.Id;
    }

    private static string Playlist(string name, params string[] artistTitle)
    {
        var items = new StringBuilder();
        for (var i = 0; i < artistTitle.Length; i += 2)
        {
            if (i > 0)
            {
                items.Append(',');
            }

            items.Append("{\"track\":{\"artistName\":\"").Append(artistTitle[i]).Append("\",\"trackName\":\"").Append(artistTitle[i + 1]).Append("\"}}");
        }

        return "{\"playlists\":[{\"name\":\"" + name + "\",\"items\":[" + items + "]}]}";
    }

    private static string ListenArray(int count)
    {
        var builder = new StringBuilder();
        builder.Append('[');
        for (var i = 0; i < count; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append("{\"endTime\":\"2024-01-02 03:04\",\"artistName\":\"A\",\"trackName\":\"T");
            builder.Append(i);
            builder.Append("\",\"msPlayed\":1}");
        }

        builder.Append(']');
        return builder.ToString();
    }

    private static async Task Wait(Func<HistoryImportPhase> phase, HistoryImportPhase expected)
    {
        for (var i = 0; i < 50 && phase() != expected; i++)
        {
            await Task.Delay(20);
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static async Task WaitPast(HistoryImportViewModel model)
    {
        for (var i = 0; i < 50 && model.Past.Count < 2; i++)
        {
            await Task.Delay(20);
        }
    }

    private sealed class RevokedPicker : IHistoryFilePicker
    {
        public Task<HistoryFileChoice?> PickAsync() =>
            Task.FromException<HistoryFileChoice?>(new System.Security.SecurityException("Document grant revoked."));
    }

    private sealed class FixedPicker(string path, string name) : IHistoryFilePicker
    {
        public Task<HistoryFileChoice?> PickAsync()
        {
            return Task.FromResult<HistoryFileChoice?>(new HistoryFileChoice(name, path));
        }
    }

    private sealed class SyncProgress(Action<ParseProgress> report) : IProgress<ParseProgress>
    {
        public void Report(ParseProgress value) => report(value);
    }

    private sealed class GateStream(byte[] data, bool canSeek = true) : Stream
    {
        private int _pos;

        public override bool CanRead => true;

        public override bool CanSeek => canSeek;

        public override bool CanWrite => false;

        public override long Length => data.Length;

        public override long Position
        {
            get => _pos;
            set => _pos = (int)value;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= data.Length)
            {
                return 0;
            }

            var n = Math.Min(count, Math.Min(canSeek ? 64 : 7, data.Length - _pos));
            Buffer.BlockCopy(data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }
    }
}
