using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Recommendations;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Library;
using PocketMusic.Player;
using PocketMusic.Search;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.LibraryUi;

/// <summary>
/// The recommendations on the library pages: the reactions of the menus, the ⓘ and the shown rows of a generated list, the switch of a
/// playlist, the similar artists and the mark in the history.
/// </summary>
public sealed partial class LibraryScreenTests
{
    private static string[] SheetRows(ShellHarness h) => h.View.Sheets.Children.Skip(1).Where(layer => layer.IsEnabled)
        .SelectMany(layer => layer.GetVisualDescendants()).OfType<Button>().Select(b => AutomationProperties.GetName(b) ?? "").ToArray();

    private static long Rows(ShellHarness h, string sql) => h.Library.Count(sql);

    private static void Undo(ShellHarness h)
    {
        h.Snackbars.Current!.Operation!.Undo();
    }

    [AvaloniaTest]
    public async Task LessLikeThisInTheTrackMenuIsNotedAndCanBeUndone()
    {
        await using var h = Start(recommendations: true);
        actions.Show(1, TrackMenuContext.Search);

        h.Click(Button(h.View.Sheets, "Меньше такого"));
        ShellHarness.PumpUntil(() => SheetRows(h).Any(name => name.StartsWith("Не играть никогда", StringComparison.Ordinal)));
        Assert.That(SheetRows(h), Is.EqualTo(new[] { "Меньше такого", "Не играть никогда этот трек", "Не играть никогда исполнителя Pearl Jam" }));

        h.Click(Button(h.View.Sheets, "Меньше такого"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Учтём"));
        Assert.That(h.View.Sheets.Children.Skip(1).Any(layer => layer.IsEnabled), Is.False, "the sheet is closed");
        Assert.That(Rows(h, "SELECT count(*) FROM taste_signal WHERE kind = 'less_like'"), Is.EqualTo(2), "the track and its artist");

        Undo(h);
        ShellHarness.PumpUntil(() => Rows(h, "SELECT count(*) FROM taste_signal") == 0);
        Assert.That(Rows(h, "SELECT count(*) FROM taste_signal"), Is.Zero);
    }

    [AvaloniaTest]
    public async Task NeverInTheMenuOfAnArtistExcludesThem()
    {
        await using var h = Start(recommendations: true);
        var row = await actions.ObjectAsync(new ArtistRef(1));
        await actions.MenuAsync(row!, null);

        h.Click(Button(h.View.Sheets, "Исключить исполнителя"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);

        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Исполнитель исключён"));
        Assert.That(Rows(h, "SELECT target_id FROM feedback WHERE kind = 'never' AND target_type = 'artist'"), Is.EqualTo(1));
        Undo(h);
        ShellHarness.PumpUntil(() => Rows(h, "SELECT count(*) FROM feedback") == 0);
        Assert.That(Rows(h, "SELECT count(*) FROM feedback"), Is.Zero);
    }

    [AvaloniaTest]
    public async Task TheMenusOfATrackAndOfItsArtistExcludeTheArtistAndTakeItBack()
    {
        await using var h = Start(recommendations: true);
        actions.Show(1, TrackMenuContext.Search);
        ShellHarness.PumpUntil(() => SheetRows(h).Any(name => name.StartsWith("Исключить исполнителя", StringComparison.Ordinal)));
        Assert.That(SheetRows(h).Single(name => name.StartsWith("Исключить исполнителя", StringComparison.Ordinal)), Does.Contain("Pearl Jam"));
        h.Click(Find<Button>(h.View.Sheets, b => AutomationProperties.GetName(b)?.StartsWith("Исключить исполнителя", StringComparison.Ordinal) == true)!);
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Исполнитель исключён"));

        await actions.MenuAsync((await actions.ObjectAsync(new ArtistRef(1)))!, null);
        Assert.That(SheetRows(h), Has.None.EqualTo("Исключить исполнителя").And.Contain("Вернуть исполнителя"));
        h.View.Sheets.TryCloseTop();
        h.Pump();
        actions.Show(1, TrackMenuContext.Search);
        ShellHarness.PumpUntil(() => SheetRows(h).Any(name => name.StartsWith("Вернуть исполнителя", StringComparison.Ordinal)));
        Assert.That(SheetRows(h).Any(name => name.StartsWith("Исключить исполнителя", StringComparison.Ordinal)), Is.False);
        h.Click(Find<Button>(h.View.Sheets, b => AutomationProperties.GetName(b)?.StartsWith("Вернуть исполнителя", StringComparison.Ordinal) == true)!);
        ShellHarness.PumpUntil(() => Rows(h, "SELECT count(*) FROM feedback") == 0);
        Assert.That(Rows(h, "SELECT count(*) FROM feedback"), Is.Zero);
    }

    [AvaloniaTest]
    public async Task AReasonByTheSoundOpensTheTrackItNames()
    {
        await using var h = Start(recommendations: true);
        var album = h.Library.Read(c => c.Scalar<long>("SELECT release_id FROM track WHERE id = 3"));
        var reason = new Explanation(ExplanationKind.SoundsLike, "Song 000003", "Pearl Jam", "Земфира", 3);

        await h.Recommendations!.ShowWhyAsync(h.View.Sheets, 1, reason, "mix", open: actions.Open);
        ShellHarness.PumpUntil(() => Find<TextBlock>(h.View.Sheets, t => t.Name == "WhyReason") is not null);
        Assert.That(Find<TextBlock>(h.View.Sheets, t => t.Name == "WhyReason")!.Text, Is.EqualTo("Похоже по звучанию на „Song 000003“, Земфира"));
        Assert.That(SheetRows(h), Has.Length.EqualTo(6));
        Assert.That(SheetRows(h)[0], Does.StartWith("Открыть трек, "));

        h.Click(Find<Button>(h.View.Sheets, b => AutomationProperties.GetName(b)?.StartsWith("Открыть трек", StringComparison.Ordinal) == true)!);
        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new AlbumRef(album, 3)));

        // A track that is gone since cannot be opened; the reason stays as it was.
        h.View.FinishTransitions();
        await h.Recommendations.ShowWhyAsync(h.View.Sheets, 1, reason with { TrackId = 999_999 }, "mix", open: actions.Open);
        ShellHarness.PumpUntil(() => Find<TextBlock>(h.View.Sheets, t => t.Name == "WhyReason") is not null);
        Assert.That(SheetRows(h), Is.EqualTo(new[] { "Больше такого", "Меньше такого", "Не сейчас", "Исключить исполнителя, Pearl Jam", "Никогда" }));
        Assert.That(h.View.Sheets.TryCloseTop(), Is.True);
        h.View.FinishTransitions();
    }

    [AvaloniaTest]
    public async Task AReasonByTheSoundOpensOnlyWhatTheLibraryShows()
    {
        await using var h = Start(recommendations: true);
        async Task<string[]> RowsAsync(long track)
        {
            await h.Recommendations!.ShowWhyAsync(h.View.Sheets, 1, new Explanation(ExplanationKind.SoundsLike, "Песня", TrackId: track), "mix", open: actions.Open);
            ShellHarness.PumpUntil(() => Find<TextBlock>(h.View.Sheets, t => t.Name == "WhyReason") is not null);
            return SheetRows(h);
        }

        void Close()
        {
            Assert.That(h.View.Sheets.TryCloseTop(), Is.True);
            h.View.FinishTransitions();
        }

        foreach (var change in new[] { "hidden_at = 1", "hidden_at = NULL, state = 'trashed', trashed_at = 1" })
        {
            await h.Library.Writer.ExecuteAsync(c => c.Execute($"UPDATE track SET {change} WHERE id = 3"));
            Assert.That(await RowsAsync(3), Has.Length.EqualTo(5), change);
            Close();
        }

        // Without an album the folder of the file shows the track, and stands at it.
        await h.Library.Writer.ExecuteAsync(c => c.Execute("UPDATE track SET release_id = NULL WHERE id = 5"));
        var folder = Path.GetDirectoryName(h.Library.Read(c => c.Scalar<string>("SELECT f.path FROM v_track_playable_file p JOIN file f ON f.id = p.file_id WHERE p.track_id = 5")))!;
        Assert.That(await RowsAsync(5), Has.Length.EqualTo(6));
        h.Click(Find<Button>(h.View.Sheets, b => AutomationProperties.GetName(b)?.StartsWith("Открыть трек", StringComparison.Ordinal) == true)!);
        h.View.FinishTransitions();

        Assert.That(h.Shell.SelectedTab.Stack.Top.Target, Is.EqualTo(new FolderRef(folder, 5)));
        ShellHarness.PumpUntil(() => h.View.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text?.Contains("Song 000005", StringComparison.Ordinal) == true));
    }

    [AvaloniaTest]
    public async Task ATrackWithNeverStillPlaysWhenTheOwnerTouchesIt()
    {
        await using var h = Start(recommendations: true);
        var targets = await h.Recommendations!.Reactions.TargetsAsync(1);
        await h.Recommendations.Reactions.NeverAsync(targets!.Track, "test");

        Assert.That(await actions.PlayAsync(LibraryScreenModel.Contents(new AlbumRef(1)), "Album 1", 1), Is.True);
        Assert.That(h.Playback.State.Queue.Current?.TrackId, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task AGeneratedListShowsWhyRecordsItsSeenRowsAndCannotBeEdited()
    {
        await using var h = Start(recommendations: true);
        var reason = new Explanation(ExplanationKind.MemberOf, "Земфира", "Pearl Jam");
        await h.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO playlist(id,name,name_norm,kind,source,created_at,modified_at) VALUES(50,'Микс 1','микс 1','generated',@mix,1,7)", ("@mix", RecommendationSurfaces.Mix));
            for (var i = 0; i < 20; i++)
            {
                c.Execute("INSERT INTO playlist_item(playlist_id,pos,track_id,reason_json) VALUES(50,@pos,@track,@reason)", ("@pos", i), ("@track", i + 1), ("@reason", reason.ToJson()));
            }
        });
        Assert.That(await actions.Catalogue.List(new(Section.Playlists, new(ListSort.Name))).CountAsync(), Is.Zero, "it is not a playlist of the owner");

        Assert.That(h.Navigator.Open(new PlaylistRef(50)), Is.True);
        h.View.FinishTransitions();
        Button? info = null;
        ShellHarness.PumpUntil(() => (info = Find<Button>(Screen(h), b => b.Name == "TrackRowInlineAction")) is not null);
        Assert.That(AutomationProperties.GetName(info!), Is.EqualTo("Почему этот трек, Song 000001"));
        Assert.That(Find<Button>(Screen(h), b => Label(b) == "Изменить"), Is.Null);

        // A row counts after a second on the screen; those below the edge do not.
        ShellHarness.PumpUntil(() => Find<TrackRow>(Screen(h), _ => true) is not null);
        ShellHarness.RunUntil(() =>
        {
            h.Playback.Clock.Advance(TimeSpan.FromMilliseconds(200));
            return Rows(h, "SELECT count(*) FROM exposure") > 0;
        });
        Assert.That(Rows(h, "SELECT count(*) FROM exposure WHERE surface = 'mix' AND list_id = 'playlist:50:7'"), Is.InRange(1, 14));
        Assert.That(Rows(h, "SELECT count(*) FROM exposure WHERE position = 19"), Is.Zero);

        h.Click(info!);
        ShellHarness.PumpUntil(() => Find<TextBlock>(h.View.Sheets, t => t.Name == "WhyReason") is not null);
        Assert.That(Find<TextBlock>(h.View.Sheets, t => t.Name == "WhyReason")!.Text, Is.EqualTo("Участник группы Земфира"));
        Assert.That(SheetRows(h), Is.EqualTo(new[] { "Больше такого", "Меньше такого", "Не сейчас", "Исключить исполнителя, Pearl Jam", "Никогда" }));

        h.Click(Button(h.View.Sheets, "Больше такого"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);
        Assert.That(h.Snackbars.Current!.Text, Is.EqualTo("Учтём"));
        Assert.That(Rows(h, "SELECT count(*) FROM taste_signal WHERE kind = 'more_like' AND target_type = 'artist' AND surface = 'mix'"), Is.EqualTo(1));

        await actions.MenuAsync((await actions.ObjectAsync(new PlaylistRef(50)))!, null);
        Assert.That(SheetRows(h), Has.None.EqualTo("Изменить").And.None.EqualTo("Удалить плейлист").And.None.EqualTo("Не учитывать в рекомендациях"));
    }

    [AvaloniaTest]
    public async Task AGeneratedListPlayedOrAddedFromTheLibraryLeavesOutDislikedTracks()
    {
        await using var h = Start(recommendations: true);
        await h.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO playlist(id,name,name_norm,kind,source,created_at,modified_at) VALUES(50,'Микс 1','микс 1','generated',@mix,1,7)", ("@mix", RecommendationSurfaces.Mix));
            for (var i = 0; i < 4; i++)
            {
                c.Execute("INSERT INTO playlist_item(playlist_id,pos,track_id) VALUES(50,@pos,@track)", ("@pos", i), ("@track", i + 1));
            }
        });
        await h.Recommendations!.Reactions.ReactAsync(1, TasteReaction.LessLike, "mix");
        h.Playback.Catalogue.Disliked.Add(1);
        var row = (await actions.ObjectAsync(new PlaylistRef(50)))!;

        await actions.ExecuteAsync(LibraryAction.Play, row, null);
        Assert.That(h.Playback.State.Queue.Current?.TrackId, Is.EqualTo(2));
        Assert.That(h.Playback.State.Queue.Entries.Select(e => e.TrackId), Is.EqualTo(new long[] { 1, 2, 3, 4 }), "it stays in its place");

        await actions.ExecuteAsync(LibraryAction.Append, row, null);
        Assert.That(h.Playback.Calls[^1], Is.EqualTo("AddToEnd(2,3,4)"));
    }

    [AvaloniaTest]
    public async Task APlaylistCanBeLeftOutFromItsMenuAndItsEditor()
    {
        await using var h = Start(recommendations: true);
        var id = await actions.Playlists.CreateAsync("Для сна", [1, 2]);
        var row = await actions.ObjectAsync(new PlaylistRef(id));
        await actions.MenuAsync(row!, null);
        h.Click(Button(h.View.Sheets, "Не учитывать в рекомендациях"));
        ShellHarness.PumpUntil(() => h.Snackbars.Current is not null);
        Assert.That(await actions.Playlists.IsExcludedAsync(id), Is.True);

        await actions.MenuAsync(row!, null);
        Assert.That(SheetRows(h), Has.Member("Не учитывать в рекомендациях, включено"));
        h.View.Sheets.TryCloseTop();

        Assert.That(h.Navigator.Open(new PlaylistRef(id)), Is.True);
        h.View.FinishTransitions();
        Rendered(h, "Плейлист не учитывается в рекомендациях");
        Screen(h).BeginEdit();
        SettingsRow? toggle = null;
        ShellHarness.PumpUntil(() => (toggle = Find<SettingsRow>(Screen(h), r => r.Name == "ExcludePlaylistSwitch")) is { IsOn: true });
        Assert.That(toggle!.IsOn, Is.True);
        Assert.That(toggle.Description, Is.EqualTo("Прослушивания и порядок треков не влияют на ваш вкус"));
        h.Click((Button)toggle.FocusTarget);
        ShellHarness.PumpUntil(() => Rows(h, "SELECT count(*) FROM playlist WHERE exclude_from_recs = 1") == 0);
        Assert.That(await actions.Playlists.IsExcludedAsync(id), Is.False);
        Assert.That(toggle.IsOn, Is.False);
    }

    [AvaloniaTest]
    public async Task DeletingAPlaylistAndUndoKeepTheSwitch()
    {
        await using var h = Start(recommendations: true);
        var id = await actions.Playlists.CreateAsync("Для сна", [1]);
        await actions.Playlists.SetExcludedAsync(id, true);

        var undo = await actions.Playlists.DeleteAsync(id, Path.Combine(h.Library.Root, "undo"));
        await undo.UndoAsync();

        Assert.That(await actions.Playlists.IsExcludedAsync(id), Is.True);
    }

    [AvaloniaTest]
    public async Task SimilarArtistsStandOnThePageWithTheirReasons()
    {
        const string outside = "00000000-0000-4000-8000-000000000009";
        await using var h = Start(recommendations: true, height: 2400, arrange: shell => shell.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("UPDATE artist SET mbid = '00000000-0000-4000-8000-000000000001' WHERE id = 1; UPDATE artist SET mbid = '00000000-0000-4000-8000-000000000002' WHERE id = 2");
            c.Execute("INSERT INTO graph_artist(key,mbid,name) VALUES(@key,@mbid,'Чужой')", ("@key", ArtistGraph.Node(outside)), ("@mbid", outside));
            var self = ArtistGraph.Node("00000000-0000-4000-8000-000000000001");
            ArtistGraphStore.Write(c, [new(self, ArtistGraph.Node("00000000-0000-4000-8000-000000000002"), ArtistEdgeKind.Similar, 1),
                new(ArtistGraph.Node(outside), self, ArtistEdgeKind.Member, 0.5)], 1);
        }).GetAwaiter().GetResult());
        NetworkArtistRef? opened = null;
        h.Navigator.Pages.Register<NetworkArtistRef>(target => opened = target, _ => new TextBlock { Text = "network" });

        Assert.That(h.Navigator.Open(new ArtistRef(1)), Is.True);
        h.View.FinishTransitions();
        ItemRow[] Similar() => Find<ListBox>(Screen(h), _ => true)!.Items.OfType<ListSlot>().Select(s => s.Content).OfType<ItemRow>().Where(r => r.Name == "SimilarArtist").ToArray();
        ShellHarness.PumpUntil(() => Similar().Length > 0);

        Assert.That(Similar().Select(r => AutomationProperties.GetName(r.Surface)), Is.EqualTo(new[]
        {
            "Pearl Jam, Слушатели Земфира часто слушают и Pearl Jam, В коллекции", "Чужой, Участник группы Земфира",
        }));
        h.Click(Similar()[1].Surface);
        Assert.That(opened, Is.EqualTo(new NetworkArtistRef("", "Чужой", Mbid: outside)));
    }

    [AvaloniaTest]
    public async Task WithoutEdgesThereIsNoSectionOfSimilarArtists()
    {
        await using var h = Start(recommendations: true);
        Assert.That(h.Navigator.Open(new ArtistRef(1)), Is.True);
        h.View.FinishTransitions();
        ListBox List() => Find<ListBox>(Screen(h), _ => true)!;
        ShellHarness.PumpUntil(() => List().Items.OfType<ListSlot>().Any(s => s.Spec is not null) && Screen(h).Quiet);

        Assert.That(List().Items.OfType<ListSlot>().Select(s => s.Content).OfType<TextBlock>().Select(t => t.Text), Has.None.EqualTo("Похожие исполнители"));
    }

    [AvaloniaTest]
    public async Task TheHistoryMarksWhatWasNotCounted()
    {
        await using var h = Start(recommendations: true);
        await h.Library.Writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO play_event(track_id,recording_id,session_id,started_at_utc,tz_offset_min,ended_at_utc,duration_ms,played_ms,max_pos_ms,end_reason,
                surface_type,surface_id,initiated_by,route,last_checkpoint_at_utc,counted,excluded)
            VALUES (1,1,'a',1,0,100,60000,60000,60000,'completed','album','1','user','speaker',100,1,0),
                (1,1,'b',200,0,300,60000,60000,60000,'completed','album','1','user','speaker',300,1,1),
                (2,2,'a',1,0,100,60000,60000,60000,'completed','album','2','user','speaker',100,1,1),
                (2,2,'b',200,0,300,60000,60000,60000,'completed','album','2','user','speaker',300,1,0)
            """));

        var rows = await actions.Catalogue.List(new(Section.History, new(ListSort.LastPlayed, true))).GetPageAsync(0);
        Assert.That(rows.Select(r => (r.Id, r.Status)), Is.EquivalentTo(new[] { (1L, "excluded"), (2L, "visible") }), "the last listen decides");

        Assert.That(h.Navigator.Open(new RecentlyPlayedRef()), Is.True);
        h.View.FinishTransitions();
        ShellHarness.PumpUntil(() => Find<TextBlock>(Screen(h), t => t.Text == "Не учитывалось") is not null);
        Assert.That(Find<TextBlock>(Screen(h), t => t.Text == "Не учитывалось"), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task ARowThatIsCoveredOrLeftStartsItsSecondAnew()
    {
        using var host = new CarHost();
        await using var h = Start(recommendations: true, configureRoots: (shell, _) =>
            shell.CarMode = new(host.Mode, shell.NowPlaying, actions, shell.Haptics, new(shell.Library.Writer), shell.Library.Log.For<CarModeViewModel>()));
        var reason = new Explanation(ExplanationKind.MemberOf, "Земфира", "Pearl Jam");
        await h.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute("INSERT INTO playlist(id,name,name_norm,kind,source,created_at,modified_at) VALUES(50,'Микс 1','микс 1','generated',@mix,1,7)", ("@mix", RecommendationSurfaces.Mix));
            c.Execute("INSERT INTO playlist_item(playlist_id,pos,track_id,reason_json) VALUES(50,0,1,@reason)", ("@reason", reason.ToJson()));
        });
        Assert.That(h.Navigator.Open(new PlaylistRef(50)), Is.True);
        h.View.FinishTransitions();
        var screen = Screen(h);
        ShellHarness.RunUntil(RowIsVisible);

        var shortStay = TimeSpan.FromMilliseconds(700);
        var absence = TimeSpan.FromSeconds(30);

        // Cover and uncover between samples so each interruption must reset the row on its own.
        Stand(shortStay);
        await actions.MenuAsync((await actions.ObjectAsync(new PlaylistRef(50)))!, null);
        Assert.That(h.View.HasSheet, Is.True);
        h.Playback.Clock.Advance(absence);
        Assert.That(h.View.Sheets.TryCloseTop(), Is.True);

        Stand(shortStay);
        host.Mode.OpenManually();
        h.Playback.Clock.Advance(absence);
        host.Mode.Exit();

        Stand(shortStay);
        h.Shell.IsInBackground = true;
        h.Playback.Clock.Advance(absence);
        h.Shell.IsInBackground = false;

        Stand(shortStay);
        Assert.That(h.Navigator.Open(new AlbumRef(1)), Is.True);
        // Return before the dispatcher can detach the old page or sample its rows again.
        h.Playback.Clock.Advance(absence);
        Assert.That(h.Shell.HandleBack(), Is.True);
        h.View.FinishTransitions();
        Assert.That(Screen(h), Is.SameAs(screen));

        Stand(shortStay);
        Assert.That(await ExposureCount(), Is.Zero, "no stay was a whole second");
        Stand(TimeSpan.FromMilliseconds(600));
        Assert.That(await ExposureCount(), Is.EqualTo(1));

        bool RowIsVisible() => Find<TrackRow>(screen, r => r.Bounds.Height > 0 &&
            Find<Button>(r, b => b.Name == "TrackRowInlineAction") is not null) is not null;

        void Stand(TimeSpan time)
        {
            Assert.That(RowIsVisible(), Is.True, "the generated row is visible");
            screen.ObserveRows();
            h.Playback.Clock.Advance(time);
            screen.ObserveRows();
        }

        // Read behind any exposures already queued by ObserveRows.
        Task<long> ExposureCount() => h.Library.Writer.ExecuteAsync(c => c.Scalar<long>("SELECT count(*) FROM exposure"));
    }

    [AvaloniaTest]
    public async Task AGeneratedListGivesItsEditionToTheQueue()
    {
        await using var h = Start(recommendations: true);
        await h.Library.Writer.ExecuteAsync(c => c.Execute(
            """
            INSERT INTO playlist(id,name,name_norm,kind,source,created_at,modified_at) VALUES(50,'Микс 1','микс 1','generated','mix',1,7);
            INSERT INTO playlist_item(playlist_id,pos,track_id) VALUES(50,3,1),(50,5,2);
            """));

        Assert.That(await actions.PlayAsync(LibraryScreenModel.Contents(new PlaylistRef(50)), "Микс 1", 2), Is.True);

        Assert.That(h.Playback.State.Queue.Entries.Select(e => (e.TrackId, e.EffectiveOrigin.ListId, e.EffectiveOrigin.ListRow)),
            Is.EqualTo(new (long, string?, int?)[] { (1, "playlist:50:7", 3), (2, "playlist:50:7", 5) }));
    }
}
