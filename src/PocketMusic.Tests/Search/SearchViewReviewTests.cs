using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Search;
using PocketMusic.Shell;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Search;

/// <summary>
/// Regressions of the review of the search screen.
/// </summary>
public sealed class SearchViewReviewTests
{
    private static IEnumerable<T> All<T>(SearchRig rig) where T : Visual => rig.View.GetVisualDescendants().OfType<T>();

    private static T? Find<T>(SearchRig rig, Func<T, bool> match) where T : Control => All<T>(rig).FirstOrDefault(c => c.IsEffectivelyVisible && match(c));

    private static bool HasText(SearchRig rig, string text) => Find<TextBlock>(rig, t => t.Text == text) != null;

    private static void Await(SearchRig rig, Func<bool> condition)
    {
        ShellHarness.PumpUntil(condition);
        rig.Harness.Pump();
        Assert.That(condition(), Is.True);
    }

    private static void Type(SearchRig rig, string text)
    {
        rig.View.Field.Box.Text = text;
        rig.Harness.Pump();
    }

    private static Button ButtonNamed(SearchRig rig, string name)
    {
        Button? button = null;
        ShellHarness.PumpUntil(() => (button = Find<Button>(rig, b => AutomationProperties.GetName(b) == name || b.Content as string == name)) != null);
        return button ?? throw new AssertionException($"No visible button «{name}»");
    }

    private static void Press(SearchRig rig, Button button)
    {
        button.Command!.Execute(button.CommandParameter);
        rig.Harness.Pump();
    }

    private static void Show(SearchRig rig, string query)
    {
        Type(rig, query);
        Await(rig, () => rig.Model.Results?.Query == query && rig.Model.State != SearchScreenState.Recent);
    }

    private static TagSnapshot Tags(string title, string artist, string album, string? genre = null) => new()
    {
        Title = title, Artists = [artist], AlbumArtist = artist, Album = album, TrackNumber = 1, Genres = genre is null ? [] : [genre],
    };

    private static void Index(SearchRig rig, string path, TagSnapshot tags) =>
        Task.Run(() => rig.Harness.Library.IndexAsync(rig.Harness.Library.Lib(path.Split('/')), tags)).GetAwaiter().GetResult();

    // Папки и длинные списки

    [AvaloniaTest]
    public async Task Folders_ShowAllOpensTheFullList()
    {
        await using var h = new Disposer(SearchRig.Start(golden: false, arrange: lib =>
        {
            for (var i = 1; i <= 4; i++)
            {
                Task.Run(() => lib.IndexAsync(lib.Lib("Band", "Mixtape " + i, "1.mp3"), Tags("Song " + i, "Band", "Mixtape " + i))).GetAwaiter().GetResult();
            }
        }));
        var rig = h.Rig;
        Show(rig, "mixtape");
        Assert.That(rig.Model.Results!.Folders, Has.Count.EqualTo(3));
        rig.Harness.Click(ButtonNamed(rig, SearchTexts.ShowAllName(SearchTexts.Folders)));
        Await(rig, () => rig.Model.Results?.Chip == SearchChip.Folders && rig.Model.Results.Folders.Count == 4);
        Assert.That(All<TextBlock>(rig).Count(t => t.Text is { } x && x.StartsWith("Mixtape ", StringComparison.Ordinal)), Is.GreaterThanOrEqualTo(4));
        Assert.That(All<Chip>(rig).Count(c => c.Selected), Is.Zero, "the folder list has no chip");
    }

    private static SearchRig LongList(int tracks) => SearchRig.Start(golden: false, arrange: lib =>
        Task.Run(() => lib.Writer.ExecuteAsync(c =>
        {
            for (var i = 1; i <= tracks; i++)
            {
                var name = "paged " + i.ToString("D3", System.Globalization.CultureInfo.InvariantCulture);
                PocketMusic.Core.Library.Data.Sql.Execute(c, "INSERT INTO recording(id, title) VALUES (@i, @t)", ("@i", i), ("@t", name));
                PocketMusic.Core.Library.Data.Sql.Execute(c, "INSERT INTO track(id, recording_id, title_norm, added_at) VALUES (@i, @i, @n, @i)", ("@i", i), ("@n", name));
            }
        })).GetAwaiter().GetResult());

    [AvaloniaTest]
    public async Task LongList_RealisesOnlyTheRowsAroundTheViewport_AndLoadsTheNextPages()
    {
        await using var h = new Disposer(LongList(260));
        var rig = h.Rig;
        Show(rig, "paged");
        rig.Harness.Click(Find<Chip>(rig, c => c.Name == "ChipTracks")!);
        Await(rig, () => rig.Model.Results?.Chip == SearchChip.Tracks && All<TrackRow>(rig).Any());

        Assert.That(rig.Model.Results!.Tracks, Has.Count.EqualTo(100));
        Assert.That(All<TrackRow>(rig).Count(), Is.LessThan(60), "a window of rows, not the whole page");

        for (var step = 0; step < 12 && rig.Model.Results!.Tracks.Count < 260; step++)
        {
            rig.View.Scroller.Offset = new Vector(0, rig.View.Scroller.Extent.Height);
            rig.Harness.Pump();
            ShellHarness.PumpUntil(() => rig.Model.Results!.Tracks.Count > 100 * (step + 1) || rig.Model.Results.Tracks.Count == 260);
        }

        Assert.That(rig.Model.Results!.Tracks, Has.Count.EqualTo(260), "the last match is reachable");
        rig.View.Scroller.Offset = new Vector(0, rig.View.Scroller.Extent.Height);
        rig.Harness.Pump();
        Assert.That(All<TrackRow>(rig).Select(r => r.Model.Title), Does.Contain("paged 260"));
        Assert.That(All<TrackRow>(rig).Count(), Is.LessThan(60));
    }

    [AvaloniaTest]
    public async Task ScrollingForwardOneRowAtATimeKeepsTheViewportAlignedWithTheResults()
    {
        await using var h = new Disposer(LongList(150));
        var rig = h.Rig;
        Show(rig, "paged");
        rig.Harness.Click(Find<Chip>(rig, c => c.Name == "ChipTracks")!);
        Await(rig, () => rig.Model.Results?.Chip == SearchChip.Tracks && All<TrackRow>(rig).Any());

        var scroll = rig.View.Scroller;
        var viewport = scroll.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ScrollContentPresenter>()
            .Single(presenter => presenter.TemplatedParent == scroll);
        var first = All<TrackRow>(rig).First();
        var height = first.Bounds.Height;
        var origin = first.TranslatePoint(default, viewport)!.Value.Y;

        for (var index = 20; index <= 30; index++)
        {
            scroll.Offset = new Vector(0, origin + index * height + 1);
            rig.Harness.Pump();

            var top = All<TrackRow>(rig).Single(row =>
            {
                var y = row.TranslatePoint(default, viewport)!.Value.Y;
                return y <= 0 && y + row.Bounds.Height > 0;
            });
            Assert.That(top.Model.Title, Is.EqualTo(rig.Model.Results!.Tracks[index].Title), $"row at offset {scroll.Offset.Y}");
        }
    }

    [AvaloniaTest]
    public async Task ScrollingBackKeepsSharedRowsThatAreStillInTheViewport()
    {
        await using var h = new Disposer(LongList(150));
        var rig = h.Rig;
        Show(rig, "paged");
        rig.Harness.Click(Find<Chip>(rig, c => c.Name == "ChipTracks")!);
        Await(rig, () => rig.Model.Results?.Chip == SearchChip.Tracks && All<TrackRow>(rig).Any());

        var height = All<TrackRow>(rig).First().Bounds.Height;
        rig.View.Scroller.Offset = new Vector(0, 20 * height);
        rig.Harness.Pump();
        var rows = All<TrackRow>(rig).ToArray();
        var middle = rows[rows.Length / 2];
        rig.View.Scroller.Offset = new Vector(0, 18 * height);
        rig.Harness.Pump();
        var scrolled = All<TrackRow>(rig).ToArray();
        Assert.That(scrolled, Does.Contain(middle));
        Assert.That(scrolled.Select(row => row.Model.Title), Is.Ordered.Using<string>(StringComparer.Ordinal));
        Assert.That(scrolled, Has.Length.LessThan(60));
    }

    [AvaloniaTest]
    public async Task ReturningFromAPage_KeepsTheScrollPositionBeyondTheFirstRows()
    {
        await using var h = new Disposer(LongList(150));
        var rig = h.Rig;
        Show(rig, "paged");
        rig.Harness.Click(Find<Chip>(rig, c => c.Name == "ChipTracks")!);
        Await(rig, () => rig.Model.Results?.Chip == SearchChip.Tracks && All<TrackRow>(rig).Any());
        var rowHeight = All<TrackRow>(rig).First().Bounds.Height;
        var offset = rowHeight * 90;
        rig.View.Scroller.Offset = new Vector(0, offset);
        rig.Harness.Pump();
        Assert.That(rig.View.Scroller.Offset.Y, Is.EqualTo(offset).Within(2));

        rig.Host.Open(new ArtistRef(1));
        rig.Harness.Pump();
        Assert.That(rig.Harness.Shell.HandleBack(), Is.True);
        rig.Harness.View.FinishTransitions();
        rig.Harness.Pump();

        Await(rig, () => Math.Abs(rig.View.Scroller.Offset.Y - offset) < 4);
        Assert.That(All<TrackRow>(rig).Select(r => r.Model.Title), Does.Contain("paged 095").Or.Contain("paged 094").Or.Contain("paged 093"));
    }

    // Обновление

    [AvaloniaTest]
    public async Task HiddenTrack_LeavesTheShownResultsAndAnOpenedPlaylistLeavesTheRecentList()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "hysteria");
        var id = rig.Model.Results!.Tracks.Single().Id;
        await rig.Harness.Library.Commands.HideTracksAsync([id]);
        rig.Host.RaiseLibraryChanged();
        rig.Harness.Playback.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Await(rig, () => rig.Model.Results!.Tracks.Count == 0);
        Assert.That(All<TrackRow>(rig), Is.Empty, "no hidden track stays tappable");

        var playlist = (await rig.Search.QueryAsync("Дорога", SearchChip.Playlists)).Playlists[0];
        await rig.History.RecordObjectAsync(SearchKind.Playlist, playlist.Id);
        await rig.Model.ClearQueryAsync();
        await rig.Model.RefreshAsync();
        Await(rig, () => rig.Model.RecentObjects.Count == 1);
        await new PlaylistService(rig.Harness.Library.Writer, rig.Harness.Library.Time).DeleteAsync(playlist.Id, Path.GetTempPath());
        rig.Host.RaiseLibraryChanged();
        rig.Harness.Playback.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Await(rig, () => rig.Model.RecentObjects.Count == 0);
    }

    [AvaloniaTest]
    public async Task GenresAppearWhenTheFirstScanFinishes()
    {
        await using var h = new Disposer(SearchRig.Start(golden: false));
        var rig = h.Rig;
        Await(rig, () => rig.Model.State == SearchScreenState.Recent);
        Assert.That(rig.Model.Genres, Is.Empty);

        Index(rig, "A/Al/1.mp3", Tags("Song", "A", "Al", "Jazz"));
        rig.Host.RaiseLibraryChanged();
        rig.Harness.Playback.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Await(rig, () => rig.Model.Genres.Count == 1);
        Await(rig, () => Find<Button>(rig, b => b.Name == "GenreJazz") != null);
    }

    [AvaloniaTest]
    public async Task FixedQuery_FollowsAScan_BeforeDuringAndAfter()
    {
        await using var h = new Disposer(SearchRig.Start(golden: false));
        var rig = h.Rig;
        Show(rig, "новинка");
        Assert.That(rig.Model.State, Is.EqualTo(SearchScreenState.CollectionEmpty));

        // The scan starts: nothing found yet reads as «indexing», not as «nothing found».
        Index(rig, "A/Al/0.mp3", Tags("Другое", "A", "Al"));
        rig.Index.Current = new SearchIndexState(true, 0.2);
        rig.Index.Raise();
        rig.Harness.Playback.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Await(rig, () => rig.Model.State == SearchScreenState.IndexingEmpty);

        // A later batch indexes a match: it shows up without another keystroke.
        Index(rig, "B/Bl/1.mp3", Tags("Новинка", "B", "Bl"));
        rig.Index.Current = new SearchIndexState(true, 0.6);
        rig.Index.Raise();
        rig.Harness.Playback.Clock.Advance(TimeSpan.FromMilliseconds(400));
        Await(rig, () => rig.Model.State == SearchScreenState.Results && rig.Model.IsPartial);

        rig.Index.Current = SearchIndexState.Ready;
        rig.Index.Raise();
        Await(rig, () => !rig.Model.IsPartial);
        Assert.That(rig.Model.Results!.Tracks.Select(t => t.Title), Is.EqualTo(new[] { "Новинка" }));
    }

    [AvaloniaTest]
    public async Task EmptyCollection_WinsOverAMatchingEmptyPlaylist()
    {
        await using var h = new Disposer(SearchRig.Start(golden: false));
        var rig = h.Rig;
        await new PlaylistService(rig.Harness.Library.Writer, rig.Harness.Library.Time).CreateAsync("Дорога");
        Show(rig, "дорога");
        Assert.That(rig.Model.Results!.Playlists, Has.Count.EqualTo(1));
        Assert.That(rig.Model.State, Is.EqualTo(SearchScreenState.CollectionEmpty));
        Assert.That(ButtonNamed(rig, SearchTexts.AddFiles), Is.Not.Null);
    }

    [AvaloniaTest]
    public async Task IndexingState_HasNoButtonForTalkBack()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        rig.Index.Current = new SearchIndexState(true, 0.4);
        Show(rig, "qwzx");
        Assert.That(rig.Model.State, Is.EqualTo(SearchScreenState.IndexingEmpty));
        var state = Find<StackPanel>(rig, p => p.Name == "SearchIndexing")!;
        Assert.That(state.GetVisualDescendants().OfType<Button>(), Is.Empty);
    }

    // Действия

    [AvaloniaTest]
    public async Task TappingAnOldRow_WhileANewQueryIsPending_RemembersTheQueryThatShowedIt()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Show(rig, "земфира");
        var row = All<TrackRow>(rig).First();
        rig.Search.Gate = new TaskCompletionSource<bool>();
        Type(rig, "radiohead");

        rig.Harness.Click(Find<Button>(rig, b => AutomationProperties.GetName(b) == row.Model.Speech)!);
        ShellHarness.PumpUntil(() => rig.Harness.Playback.Calls.Contains("PlayContext(search)"));
        ShellHarness.PumpUntil(() => rig.History.QueriesAsync().GetAwaiter().GetResult().Count > 0);

        Assert.That((await rig.History.QueriesAsync()).Select(q => q.Query), Is.EqualTo(new[] { "земфира" }));
        rig.Search.Gate.SetResult(true);
    }

    [AvaloniaTest]
    public async Task EnterOnTheKeyboard_SubmitsTheQuery_SavesItAndHidesTheKeyboard()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        Assert.That(Avalonia.Input.TextInput.TextInputOptions.GetReturnKeyType(rig.View.Field.Box), Is.EqualTo(Avalonia.Input.TextInput.TextInputReturnKeyType.Search));
        Show(rig, "земфира");
        rig.View.Field.Box.Focus();
        var hidden = rig.Host.KeyboardHidden;

        rig.Harness.Window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        ShellHarness.PumpUntil(() => rig.History.QueriesAsync().GetAwaiter().GetResult().Count == 1);

        Assert.That((await rig.History.QueriesAsync()).Select(q => q.Query), Is.EqualTo(new[] { "земфира" }));
        Assert.That(rig.Host.KeyboardHidden, Is.GreaterThan(hidden));
    }

    // Поле ввода

    [AvaloniaTest]
    public async Task TenCharactersTypedWithoutDelay_WhileResultsUpdate_AreAllKept()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        const string typed = "rassvetabc";
        for (var length = 1; length <= typed.Length; length++)
        {
            rig.View.Field.Box.Text = typed[..length];

            // The dispatcher runs between some of the keystrokes: results, states and the chips change while the owner types.
            if (length % 3 == 0)
            {
                rig.Harness.Pump();
            }
        }

        Await(rig, () => rig.Model.Results?.Query == typed);
        Assert.That(rig.View.Field.Box.Text, Is.EqualTo(typed));
    }

    [AvaloniaTest]
    public async Task TheModelNeverWritesTheFieldBack_EvenWhenItLagsBehindTheTyping()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        rig.View.Field.Box.Text = "abcdefghij";

        // The change event of the box is delivered late; let it settle, then bring the model out of step with the field.
        Await(rig, () => rig.Model.Query == "abcdefghij" && rig.Model.Results?.Query == "abcdefghij");
        await rig.Model.SetQueryAsync("abcde");
        await rig.Model.SelectChipAsync(SearchChip.Tracks);
        await rig.Model.SelectChipAsync(SearchChip.All);
        Await(rig, () => rig.Model.Results?.Query == "abcde");
        rig.Harness.Pump();

        Assert.That(rig.Model.Query, Is.EqualTo("abcde"), "the model kept its own text");
        Assert.That(rig.View.Field.Box.Text, Is.EqualTo("abcdefghij"), "and did not write it into the field");
    }

    [AvaloniaTest]
    public async Task OnlyTheProgramWritesTheFieldAndOnlyThroughTheReplacedQuery()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        await rig.History.RecordQueryAsync("земфира");
        await rig.Model.RefreshAsync();
        Await(rig, () => rig.Model.RecentQueries.Count == 1);
        await rig.Model.UseRecentAsync(rig.Model.RecentQueries[0]);
        Assert.That(rig.View.Field.Box.Text, Is.EqualTo("земфира"));
        await rig.Model.ClearQueryAsync();
        Assert.That(rig.View.Field.Box.Text ?? "", Is.Empty);
    }

    [AvaloniaTest]
    public async Task FocusIsShownByThePillAlone_TheBoxInsideHasNoBorderAndNoBackground()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        var field = rig.View.Field;
        var box = field.Box;
        foreach (var key in new[] { "TextControlBorderBrushFocused", "TextControlBorderBrushPointerOver", "TextControlBackgroundFocused", "TextControlBackground" })
        {
            Assert.That(box.Resources[key], Is.EqualTo(Avalonia.Media.Brushes.Transparent), key);
        }

        Assert.That(box.Resources["TextControlBorderThemeThicknessFocused"], Is.EqualTo(new Thickness(0)));
        Assert.That(field.BorderBrush, Is.EqualTo(Avalonia.Media.Brushes.Transparent), "no outline at rest");

        box.Focus();
        rig.Harness.Pump();
        Assert.That(field.BorderBrush, Is.Not.EqualTo(Avalonia.Media.Brushes.Transparent), "the pill shows the focus");
        Assert.That(field.BorderThickness, Is.EqualTo(new Thickness(2)));

        rig.Harness.Window.Focus();
        rig.View.Focus();
        rig.Harness.Pump();
    }

    [AvaloniaTest]
    public async Task Snackbar_StandsAboveTheKeyboard_SoARefusedMicrophoneIsReadWhileTheKeyboardIsUp()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        rig.Speech.Outcome = new SpeechOutcome(SpeechResult.NoPermission);
        rig.Harness.View.Insets.Override(default, keyboard: 300);
        rig.Harness.Snackbars.Show(new PocketMusic.DesignSystem.SnackbarMessage("Нет доступа к микрофону"));
        rig.Harness.Pump();

        var host = rig.Harness.Window.GetVisualDescendants().OfType<SnackbarHost>().Single();
        Assert.That(host.Margin.Bottom, Is.GreaterThanOrEqualTo(300), "above the keyboard");

        rig.Harness.View.Insets.Override(default, keyboard: 0);
        rig.Harness.Pump();
        Assert.That(host.Margin.Bottom, Is.LessThan(300), "back over the tab bar without the keyboard");
    }

    [AvaloniaTest]
    public async Task FocusedFieldWithAHiddenKeyboard_TakesTheFocusAgain_SoTheKeyboardRises()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        var box = rig.View.Field.Box;
        box.Focus();
        rig.Harness.Pump();
        var lost = 0;
        var gained = 0;
        box.LostFocus += (_, _) => lost++;
        box.GotFocus += (_, _) => gained++;

        rig.Model.FocusQueryAndSelectAll();
        rig.Harness.Pump();

        Assert.Multiple(() =>
        {
            Assert.That(lost, Is.EqualTo(1), "the focus was taken away");
            Assert.That(gained, Is.EqualTo(1), "and given again: the keyboard rises on gaining the focus");
            Assert.That(box.IsFocused, Is.True);
        });
    }

    // Голос

    [AvaloniaTest]
    public async Task Voice_SecondTouchBeforeReadinessStopsTheAttemptInsteadOfStartingAnother()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        rig.Speech.Listening = false;
        rig.Speech.Hold = new TaskCompletionSource<bool>();
        var voice = Find<Button>(rig, b => b.Name == "SearchVoice")!;

        rig.Harness.Click(voice);
        rig.Harness.Click(voice);
        ShellHarness.PumpUntil(() => rig.Speech.LastToken.IsCancellationRequested);

        Assert.Multiple(() =>
        {
            Assert.That(rig.Speech.Calls, Is.EqualTo(1));
            Assert.That(rig.Speech.LastToken.IsCancellationRequested, Is.True);
            Assert.That(rig.Host.Messages, Is.Empty, "stopping by hand is not a failure");
            Assert.That(rig.Model.IsListening, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task Voice_StopsWhenTheTabIsLeft()
    {
        await using var h = new Disposer(SearchRig.Start());
        var rig = h.Rig;
        rig.Speech.Hold = new TaskCompletionSource<bool>();
        rig.Harness.Click(Find<Button>(rig, b => b.Name == "SearchVoice")!);
        Await(rig, () => rig.Model.IsListening);

        rig.Harness.Shell.SelectTab(TabId.Home);
        rig.Harness.View.FinishTransitions();
        rig.Harness.Pump();

        ShellHarness.PumpUntil(() => rig.Speech.LastToken.IsCancellationRequested);
        Assert.That(rig.Speech.LastToken.IsCancellationRequested, Is.True);
    }

    private sealed class Disposer(SearchRig rig) : IAsyncDisposable
    {
        public SearchRig Rig { get; } = rig;

        public async ValueTask DisposeAsync()
        {
            Rig.Model.Dispose();
            await Rig.Harness.DisposeAsync();
        }
    }
}
