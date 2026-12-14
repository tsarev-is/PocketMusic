using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless.NUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Search;
using PocketMusic.Core.Search.Index;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Library;
using PocketMusic.Search;
using PocketMusic.Tests.Library;
using PocketMusic.Tests.Shell;

namespace PocketMusic.Tests.Search;

/// <summary>
/// «В текстах» on the search screen: the section after «Плейлисты», the found line with its match marked, «Играть с этой строки»,
/// the lyrics screen opened at the line, the chip «Тексты» with its empty states, a missing file, TalkBack and a large type.
/// </summary>
public sealed class LyricsSearchViewTests
{
    private const string Synced = "[00:12.40] Тёплое место, но улицы ждут\n[00:48.00] Группа крови на рукаве\n[00:54.30] Мой порядковый номер на рукаве";

    private static long _blood;
    private static long _plain;

    private static SearchRig Start(double scale = 1, Action<TempLibrary>? more = null)
    {
        return SearchRig.Start(scale: scale, arrange: lib =>
        {
            _blood = GoldenCollection.TrackId(lib, "Группа крови", "Кино");
            _plain = GoldenCollection.TrackId(lib, "Karma Police", "Radiohead");
            SetLyrics(lib, _blood, new LyricsText(null, Synced));
            SetLyrics(lib, _plain, new LyricsText("Первая строка песни\nА здесь группа крови без меток времени", null));
            more?.Invoke(lib);
        });
    }

    internal static void SetLyrics(TempLibrary lib, long track, LyricsText text)
    {
        lib.Writer.ExecuteAsync(c => LyricsRepository.SaveLookup(c, c.Scalar<long>("SELECT recording_id FROM track WHERE id = @t", ("@t", track)),
            text.IsSynced ? LyricsOutcome.Synced : LyricsOutcome.Plain, text, "query", 1, null)).GetAwaiter().GetResult();
    }

    private static IEnumerable<T> All<T>(SearchRig rig) where T : Visual => rig.View.GetVisualDescendants().OfType<T>();

    private static T? Find<T>(SearchRig rig, Func<T, bool> match) where T : Control => All<T>(rig).FirstOrDefault(c => c.IsEffectivelyVisible && match(c));

    private static T Named<T>(SearchRig rig, string name) where T : Control
    {
        T? control = null;
        ShellHarness.PumpUntil(() => (control = Find<T>(rig, c => c.Name == name)) is not null);
        return control ?? throw new AssertionException($"No visible {typeof(T).Name} named {name}.");
    }

    private static void Type(SearchRig rig, string text)
    {
        rig.View.Field.Box.Text = text;
        rig.Harness.Pump();
        ShellHarness.PumpUntil(() => rig.Model.Results?.Query == text || rig.Model.State is SearchScreenState.NothingFound or SearchScreenState.IndexingEmpty);
        rig.Harness.Pump();
    }

    private static List<string> SectionTitles(SearchRig rig) => All<TextBlock>(rig)
        .Where(t => t.IsEffectivelyVisible && AutomationProperties.GetHeadingLevel(t) == 2)
        .OrderBy(t => t.TranslatePoint(default, rig.View)!.Value.Y).Select(t => t.Text!).ToList();

    [AvaloniaTest]
    public async Task TheEmptyField_SaysThatLyricsAreSearchedToo()
    {
        var rig = Start();
        await using var shell = rig.Harness;

        Assert.That(rig.View.Field.Box.PlaceholderText, Does.Contain("текст").Or.EndWith("трек…"));
    }

    [AvaloniaTest]
    public async Task ALineOfASong_IsFoundInItsOwnSection_AfterPlaylists_WithTheMatchMarkedByWeightAndColour()
    {
        var rig = Start();
        await using var shell = rig.Harness;

        Type(rig, "группа крови на рукаве");

        // The texts of a row stand beside its press surface (ItemRow), so they are read from the row.
        var hit = (Control)Named<Control>(rig, "LyricsHit" + _blood).GetVisualParent()!;
        var line = hit.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "LyricsHitLine");
        var runs = line.Inlines!.OfType<Run>().Where(r => !string.IsNullOrEmpty(r.Text)).ToList();
        var titles = SectionTitles(rig);
        Assert.Multiple(() =>
        {
            Assert.That(titles, Does.Contain("В текстах"));
            Assert.That(titles.IndexOf("В текстах"), Is.EqualTo(titles.Count - 1), "after the sections of names («Плейлисты» among them), before nothing else here");
            Assert.That(hit.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).Where(t => !string.IsNullOrEmpty(t)), Is.SupersetOf(new[] { "Группа крови", "Кино" }));
            Assert.That(string.Concat(runs.Select(r => r.Text)), Is.EqualTo("Группа крови на рукаве"));
            Assert.That(runs.Single(r => r.FontWeight == FontWeight.Bold).Text, Is.EqualTo("Группа крови на рукаве"), "the match is bold: not only a colour");
            Assert.That(runs.Single(r => r.FontWeight == FontWeight.Bold).Foreground, Is.Not.Null.And.Not.EqualTo(line.Foreground), "and it has the accent colour");
            Assert.That(shell.Library.Count("SELECT count(*) FROM outbound_log"), Is.Zero, "the search of the collection sends nothing");
        });
    }

    [AvaloniaTest]
    public async Task NoMatchInAnyLyrics_ShowsNoSection_AndTheOthersStay()
    {
        var rig = Start();
        await using var shell = rig.Harness;

        Type(rig, "radiohead");

        Assert.That(SectionTitles(rig), Does.Not.Contain("В текстах"));
        Assert.That(SectionTitles(rig), Does.Contain("Исполнители").And.Contain("Треки"));
    }

    [AvaloniaTest]
    public async Task PlayFromThisLine_StartsASyncedTrackAtTheMarkOfTheLine_AndAPlainOneFromTheBeginning()
    {
        var rig = Start();
        await using var shell = rig.Harness;
        Type(rig, "группа крови");
        Assert.That(All<Control>(rig).Count(c => c.Name?.StartsWith("LyricsHit", StringComparison.Ordinal) == true && c is Button), Is.EqualTo(2));
        Assert.That(rig.Model.Results!.Tracks.Select(t => t.Title).ToList(), Has.Some.EqualTo("Группа крови").And.None.EqualTo("Karma Police"),
            "the track is in «Треки» by its title as well; the track that has the words only in its lyrics is not");

        shell.Click(Named<Button>(rig, "PlayFromLine" + _blood));
        ShellHarness.PumpUntil(() => shell.Playback.Calls.Any(c => c.StartsWith("PlayContext")));
        ShellHarness.Wait(TimeSpan.FromMilliseconds(50));
        Assert.Multiple(() =>
        {
            // The position goes with the queue, not as a seek after it: after a queue that had played to its end, a seek was lost
            // and the track started at 0:00.
            Assert.That(shell.Playback.Calls.TakeLast(1), Is.EqualTo(new[] { "PlayContext(search)" }), "no separate seek");
            Assert.That(shell.Playback.LastContext?.StartPositionMs, Is.EqualTo(48000), "the line with the mark 0:48");
        });

        shell.Playback.Calls.Clear();
        shell.Click(Named<Button>(rig, "PlayFromLine" + _plain));
        ShellHarness.PumpUntil(() => shell.Playback.Calls.Count > 0);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(50));
        Assert.That(shell.Playback.Calls, Is.EqualTo(new[] { "PlayContext(search)" }), "plain lyrics have no marks: the track starts from the beginning");
        Assert.That(shell.Playback.LastContext?.StartPositionMs, Is.Zero);
    }

    [AvaloniaTest]
    public async Task ATouchOnTheResult_OpensTheLyricsOfTheTrackAtTheFoundLine()
    {
        var rig = Start();
        await using var shell = rig.Harness;
        Type(rig, "порядковый номер");

        shell.Click(Named<Button>(rig, "LyricsHit" + _blood));
        ShellHarness.PumpUntil(() => rig.Host.Opened.Count > 0);

        Assert.That(rig.Host.Opened, Is.EqualTo(new[] { new TrackLyricsRef(_blood, 2) }), "the third line of the lyrics");
        Assert.That(shell.Playback.Calls, Is.Empty, "the touch plays nothing");
    }

    [AvaloniaTest]
    public async Task TheChip_ShowsOnlyTheLyricsMatches_IsRemembered_AndItsEmptyStateOffersTheNetwork()
    {
        var rig = Start();
        await using var shell = rig.Harness;
        Type(rig, "группа крови");

        shell.Click(Named<Button>(rig, "ChipLyrics"));
        ShellHarness.PumpUntil(() => rig.Model.Results?.Chip == SearchChip.Lyrics);
        shell.Pump();
        Assert.Multiple(() =>
        {
            Assert.That(AutomationProperties.GetName(Named<Button>(rig, "ChipLyrics")), Does.StartWith("Тексты"));
            Assert.That(rig.Model.Chip, Is.EqualTo(SearchChip.Lyrics));
            Assert.That(All<Button>(rig).Count(b => b.IsEffectivelyVisible && b.Name?.StartsWith("LyricsHit", StringComparison.Ordinal) == true), Is.EqualTo(2));
            Assert.That(SectionTitles(rig), Is.Empty, "no sections of other types");
        });

        // The chip is kept like the other chips: another query is searched under it.
        Type(rig, "radiohead");
        ShellHarness.PumpUntil(() => rig.Model.State == SearchScreenState.NothingFound);
        shell.Pump();
        var empty = Named<Control>(rig, "SearchNoLyrics");
        Assert.Multiple(() =>
        {
            Assert.That(rig.Model.Chip, Is.EqualTo(SearchChip.Lyrics));
            Assert.That(empty.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain("В текстах ничего не найдено"));
            Assert.That(empty.GetVisualDescendants().OfType<Button>().Single().Content, Is.EqualTo("Найти „radiohead“ в сети"));
        });

        empty.GetVisualDescendants().OfType<Button>().Single().Command!.Execute(null);
        Assert.That(rig.Host.NetworkSearches, Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task WhileTheLyricsAreIndexed_TheSectionAndTheChipSaySo_InsteadOfNothingFound()
    {
        var rig = Start();
        await using var shell = rig.Harness;

        // The index is being rebuilt after the update: the lyrics are not in it yet.
        shell.Library.Writer.ExecuteAsync(c =>
        {
            c.Execute($"DELETE FROM {SearchSchema.LyricsTable}");
            SearchIndexWriter.SetMeta(c, "build_state", "building");
        }).GetAwaiter().GetResult();
        rig.Index.Current = new SearchIndexState(true, 0.4);

        Type(rig, "группа крови");
        Assert.That(SectionTitles(rig), Does.Contain("В текстах"));
        Assert.That(Named<TextBlock>(rig, "LyricsIndexing").Text, Is.EqualTo("Индекс текстов строится"));

        shell.Click(Named<Button>(rig, "ChipLyrics"));
        ShellHarness.PumpUntil(() => rig.Model.State == SearchScreenState.IndexingEmpty);
        shell.Pump();
        var state = Named<Control>(rig, "SearchLyricsIndexing");
        Assert.That(state.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain("Индекс текстов строится"));
        Assert.That(Find<Control>(rig, c => c.Name == "SearchNoLyrics"), Is.Null, "not «В текстах ничего не найдено»");
    }

    [AvaloniaTest]
    public async Task ATrackWhoseFileIsMissing_IsGreyWithItsReason_DoesNotPlay_AndATouchShowsItsMenu()
    {
        var rig = Start(more: lib => lib.Writer.ExecuteAsync(c => c.Execute(
            "UPDATE file SET publish_state = 'missing' WHERE id IN (SELECT file_id FROM track_file WHERE track_id = @t)", ("@t", _blood))).GetAwaiter().GetResult());
        await using var shell = rig.Harness;
        Type(rig, "группа крови на рукаве");

        var hit = Named<Button>(rig, "LyricsHit" + _blood);
        var play = Named<Button>(rig, "PlayFromLine" + _blood);
        Assert.Multiple(() =>
        {
            Assert.That(hit.Opacity, Is.EqualTo(.5), "the row is grey");
            Assert.That(((Control)hit.GetVisualParent()!).GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text), Does.Contain("Файл не найден"));
            Assert.That(play.IsEffectivelyEnabled, Is.False);
            Assert.That(AutomationProperties.GetName(hit), Does.EndWith("Файл не найден"));
        });

        shell.Click(hit);
        shell.Pump();

        Assert.Multiple(() =>
        {
            Assert.That(shell.Menu.Shown, Is.EqualTo(new[] { (_blood, PocketMusic.Player.TrackMenuContext.Search) }), "the menu of a missing track holds «Найти файл» and «Убрать»");
            Assert.That(PocketMusic.Core.Library.Ui.TrackMenuBuilder.Build("missing", false, true, false, false, false).Single(),
                Is.EqualTo(new[] { PocketMusic.Core.Library.Ui.LibraryAction.Find, PocketMusic.Core.Library.Ui.LibraryAction.RemoveMissing }));
            Assert.That(rig.Host.Opened, Is.Empty);
            Assert.That(shell.Playback.Calls, Is.Empty, "playback does not start");
        });
    }

    [AvaloniaTest]
    public async Task TalkBack_ReadsTheResultAsOnePhrase_AndPlayFromThisLineIsTheNextElement()
    {
        var rig = Start();
        await using var shell = rig.Harness;
        Type(rig, "группа крови на рукаве");

        var hit = Named<Button>(rig, "LyricsHit" + _blood);
        var play = Named<Button>(rig, "PlayFromLine" + _blood);
        var row = (Panel)hit.GetVisualParent()!;
        var peer = Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(hit);

        Assert.Multiple(() =>
        {
            Assert.That(AutomationProperties.GetName(hit), Is.EqualTo("Трек „Группа крови“, Кино, в тексте: „Группа крови на рукаве“"));
            Assert.That(peer.GetChildren(), Is.Empty, "the cover and the labels are not stops of their own");
            Assert.That(row.Children.Skip(row.Children.IndexOf(hit) + 1).TakeWhile(c => c != play).Where(c => c.Focusable || c.GetVisualDescendants().Any(d => d is Avalonia.Input.InputElement { Focusable: true })),
                Is.Empty, "the button follows the row in the focus order");
            Assert.That(row.Children.IndexOf(play), Is.GreaterThan(row.Children.IndexOf(hit)));
            Assert.That(play.Focusable, Is.True);
            Assert.That(AutomationProperties.GetName(play), Is.EqualTo("Играть с этой строки: Группа крови"));
            Assert.That(Math.Min(play.Bounds.Width, play.Bounds.Height), Is.GreaterThanOrEqualTo(48));
        });
    }

    [AvaloniaTest]
    public async Task ScrollingBackOverWrappedLyricsKeepsTheVisibleLineInPlace()
    {
        var rig = SearchRig.Start(golden: false, scale: 1.5, arrange: library =>
        {
            LibraryUi.UiCollection.Seed(library, 80).GetAwaiter().GetResult();
            library.Writer.ExecuteAsync(c =>
            {
                for (var id = 1; id <= 80; id++)
                {
                    var line = id % 3 == 0 ? "morning" : "In the morning the sky was clear and we could see the hills across the river";
                    LyricsRepository.SaveLookup(c, id, LyricsOutcome.Plain, new LyricsText(line, null), "query", 1, null);
                }
            }).GetAwaiter().GetResult();
        });
        await using var shell = rig.Harness;
        Type(rig, "morning");
        await rig.Model.SelectChipAsync(SearchChip.Lyrics);
        shell.Pump();
        var scroll = rig.View.Scroller;
        scroll.Offset = new Vector(0, scroll.Extent.Height / 2);
        shell.Pump();
        var list = All<WindowedRows>(rig).Single();
        Assert.That(list.Rows.Count, Is.EqualTo(80));
        Assert.That(list.Children.Select(row => row.Bounds.Height).Distinct().Count(), Is.GreaterThan(1));
        for (var step = 0; step < 8; step++)
        {
            var row = list.Children.First(control => control.TranslatePoint(default, scroll) is { Y: > 0 });
            var before = row.TranslatePoint(default, scroll)!.Value.Y;
            scroll.Offset = scroll.Offset.WithY(scroll.Offset.Y - 120);
            shell.Pump();
            Assert.That(row.TranslatePoint(default, scroll)!.Value.Y, Is.EqualTo(before + 120).Within(2));
        }
    }

    [AvaloniaTest]
    public async Task AtDoubleFontSize_TheFoundLineWraps_InsteadOfBeingCutAtTheMatch()
    {
        var longLine = "А это очень длинная строка песни, в которой где-то в самом конце спрятаны слова группа крови на рукаве";
        var rig = Start(scale: 2, more: lib => SetLyrics(lib, _blood, new LyricsText(longLine, null)));
        await using var shell = rig.Harness;
        Type(rig, "группа крови на рукаве");

        var line = ((Control)Named<Control>(rig, "LyricsHit" + _blood).GetVisualParent()!).GetVisualDescendants().OfType<TextBlock>()
            .Single(t => t.Name == "LyricsHitLine");

        Assert.Multiple(() =>
        {
            Assert.That(line.TextWrapping, Is.EqualTo(TextWrapping.Wrap));
            Assert.That(line.TextTrimming, Is.EqualTo(TextTrimming.None));
            Assert.That(line.MaxLines, Is.Zero);
            Assert.That(string.Concat(line.Inlines!.OfType<Run>().Select(r => r.Text)), Is.EqualTo(longLine), "the whole line is there");
            Assert.That(line.Bounds.Height, Is.GreaterThan(line.FontSize * 2.5), "on several lines of the screen");
            Assert.That(line.TranslatePoint(new Point(line.Bounds.Width, 0), rig.View)!.Value.X, Is.LessThanOrEqualTo(rig.View.Bounds.Width));
        });
    }
}
