using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Library;
using PocketMusic.Core.Metadata.Lrclib;
using PocketMusic.Core.Playback;
using PocketMusic.Player;
using PocketMusic.Shell;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// The lyrics screen: the states of a track without lyrics and «Найти текст», the selection with «Поделиться» and «назад», plain
/// lyrics, the lyrics of a track that does not play, a change of track under the open screen, and what TalkBack is told.
/// </summary>
public sealed class LyricsScreenTests
{
    private const string Synced = "[00:05.00]Первая\n[00:10.00]Вторая\n[00:15.00]Третья\n[00:20.00]Четвёртая\n[00:25.00]Пятая\n[00:30.00]Шестая\n[00:35.00]Седьмая";

    private static ShellHarness Playing(LyricsText? lyrics = null, double height = 800, double fontScale = 1)
    {
        var shell = ShellHarness.Create(height: height, fontScale: fontScale);
        if (lyrics is not null)
        {
            shell.Facts.Lyrics[1] = lyrics;
        }

        shell.StartAlbum();
        shell.OpenNowPlaying();
        return shell;
    }

    /// <summary>
    /// «Текст» of the menu «⋮» of «Сейчас играет»: the way to the screen for a track that has no button «Текст».
    /// </summary>
    private static void OpenFromMenu(ShellHarness shell)
    {
        shell.Click("NowPlayingMenuButton");
        NowPlayingViewTests.ClickByName(shell, "Текст");
        ShellHarness.PumpUntil(() => shell.NowPlaying.IsLyricsOpen && shell.Find<LyricsView>("Lyrics") is not null);
        shell.Pump();
    }

    private static void OpenFromButton(ShellHarness shell)
    {
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        shell.Click("LyricsButton");
        ShellHarness.PumpUntil(() => shell.Find<Control>("LyricsLine0") is not null);
        shell.Pump();
    }

    /// <summary>
    /// Presses the button of a state the way a touch does: its command runs when the button is enabled.
    /// </summary>
    private static void Press(ShellHarness shell, string name)
    {
        var button = shell.Get<Button>(name);
        if (button.IsEffectivelyEnabled && button.Command?.CanExecute(null) == true)
        {
            button.Command.Execute(null);
        }

        shell.Pump();
    }

    private static List<string?> Texts(Control root) => root.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();

    // A track without lyrics

    [AvaloniaTest]
    public async Task ATrackWithoutLyrics_HasNoButton_AndItsMenuOpensTheScreenWithFindLyrics_WithoutAskingAnything()
    {
        await using var shell = Playing();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(50));
        Assert.That(shell.Get<Button>("LyricsButton").IsVisible, Is.False, "the button is there only for a track with lyrics");
        Assert.That(new[] { "QueueButton", "TimerButton", "OutputButton", "FormatButton" }.Select(n => shell.Get<Button>(n).IsVisible), Is.All.True);

        OpenFromMenu(shell);

        var empty = shell.Get<Control>("LyricsEmpty");
        Assert.Multiple(() =>
        {
            Assert.That(Texts(empty), Does.Contain("Текста нет"));
            Assert.That(shell.Get<Button>("LyricsEmptyAction").Content, Is.EqualTo("Найти текст"));
            Assert.That(shell.Get<Button>("LyricsEmptyAction").IsEffectivelyEnabled, Is.True);
            Assert.That(shell.Get<TextBlock>("LyricsTitle").Text, Is.EqualTo("Трек 1"));
            Assert.That(shell.Get<TextBlock>("LyricsArtist").Text, Is.EqualTo("Исполнитель"));
            Assert.That(shell.Get<Control>("LyricsCover").Bounds.Width, Is.EqualTo(56), "the cover of the track, 56 dp, by its title");
            Assert.That(AutomationProperties.GetHeadingLevel(shell.Get<TextBlock>("LyricsTitle")), Is.EqualTo(1));
            Assert.That(AutomationProperties.GetName(shell.Get<TextBlock>("LyricsTitle")), Is.EqualTo("Текст: Трек 1"));
            Assert.That(shell.Finder.Asked, Is.Empty, "opening the screen and playing the track ask nothing");
        });
    }

    [AvaloniaTest]
    public async Task RetryUnderALongExplanationIsInReachAtTheLargestFontInALowWindow()
    {
        await using var shell = Playing(height: 300, fontScale: 2);
        shell.Finder.Result = LyricsFindResult.Offline;
        shell.Click("LyricsButton");
        ShellHarness.PumpUntil(() => shell.Find<Control>("LyricsEmpty") is not null);
        shell.View.FinishTransitions();
        Press(shell, "LyricsEmptyAction");
        ShellHarness.PumpUntil(() => shell.Find<Control>("LyricsOffline") is not null);
        shell.Pump();
        var page = shell.Get<Control>("LyricsOffline").FindAncestorOfType<ScrollViewer>()!;
        Assert.That(page.Extent.Height, Is.GreaterThan(page.Viewport.Height), "the state is taller than its place");
        DesignTestApp.AssertReachable(shell.Window, shell.Get<Button>("LyricsOfflineAction"));
    }

    [AvaloniaTest]
    public async Task TheFilledButtonOfTheDarkPage_KeepsItsLabelReadable_UnderTheAccentOfALightApp()
    {
        // An accent for a light surface over the whole app: the page is dark and keeps one of its own.
        var app = Avalonia.Application.Current!;
        app.Resources["Accent"] = new Avalonia.Media.SolidColorBrush(Avalonia.Media.Color.FromRgb(0x2F, 0x5F, 0xD0));
        try
        {
            await using var shell = Playing();
            OpenFromMenu(shell);
            var find = shell.Get<Button>("LyricsEmptyAction");

            Assert.That(Contrast(find.Background, find.Foreground), Is.GreaterThanOrEqualTo(4.5), "«Найти текст» was near-black on blue, 3.4:1");
        }
        finally
        {
            app.Resources.Remove("Accent");
        }
    }

    internal static double Contrast(Avalonia.Media.IBrush? one, Avalonia.Media.IBrush? other)
    {
        static PocketMusic.Core.Presentation.Color.Rgb Of(Avalonia.Media.IBrush? brush) => brush is Avalonia.Media.ISolidColorBrush { Color: var c }
            ? PocketMusic.Core.Presentation.Color.Rgb.FromBytes(c.R, c.G, c.B)
            : throw new AssertionException("not a solid brush: " + brush);
        return Of(one).Contrast(Of(other));
    }

    [AvaloniaTest]
    public async Task FindLyrics_DisablesTheButton_ShowsSkeletonsAfter150Ms_ThenTheTextAtOnce()
    {
        await using var shell = Playing();
        OpenFromMenu(shell);
        shell.Finder.Gate = new TaskCompletionSource();
        shell.Finder.Result = LyricsFindResult.Found;
        shell.Finder.Found = new LyricsText(null, Synced);

        Press(shell, "LyricsEmptyAction");
        var lyrics = shell.NowPlaying.Lyrics!;
        Assert.Multiple(() =>
        {
            Assert.That(shell.Finder.Asked, Is.EqualTo(new long[] { 1 }), "the request goes at once, though the track plays");
            Assert.That(lyrics.State, Is.EqualTo(LyricsScreenState.Searching));
            Assert.That(shell.Get<Button>("LyricsEmptyAction").IsEffectivelyEnabled, Is.False, "the button is unavailable until the answer");
            Assert.That(shell.Find<Control>("LyricsSkeleton"), Is.Null, "no skeleton before 150 ms");
        });

        Press(shell, "LyricsEmptyAction");
        Assert.That(shell.Finder.Asked, Has.Count.EqualTo(1), "a second tap does not ask again");

        shell.Playback.Clock.Advance(TimeSpan.FromMilliseconds(151));
        ShellHarness.PumpUntil(() => shell.Find<Control>("LyricsSkeleton") is not null);
        Assert.That(shell.Find<Control>("LyricsEmptyAction"), Is.Null, "skeletons of lines stand where the text will be");

        shell.Finder.Gate.SetResult();
        ShellHarness.PumpUntil(() => shell.Find<Control>("LyricsLine6") is not null);
        shell.Pump();

        Assert.Multiple(() =>
        {
            Assert.That(lyrics.State, Is.EqualTo(LyricsScreenState.Text));
            Assert.That(shell.Find<Control>("LyricsSkeleton"), Is.Null);
            Assert.That(shell.Get<Button>("LyricsLine0").GetVisualDescendants().OfType<TextBlock>().First().Text, Is.EqualTo("Первая"));
            Assert.That(shell.NowPlaying.Lyrics, Is.SameAs(lyrics), "the same screen shows the text that was found");
        });
        ShellHarness.PumpUntil(() => shell.NowPlaying.HasLyrics);
        Assert.That(shell.Get<Button>("LyricsButton").IsVisible, Is.True, "and the button «Текст» appears without reopening anything");
    }

    [AvaloniaTest]
    [TestCase(LyricsFindResult.NotFound, "LyricsNotFound", "Текст не найден в LRCLIB", null)]
    [TestCase(LyricsFindResult.Instrumental, "LyricsInstrumental", "Инструментальный трек", null)]
    [TestCase(LyricsFindResult.Offline, "LyricsOffline", "Нет сети", "Повторить")]
    [TestCase(LyricsFindResult.Unavailable, "LyricsUnavailable", "LRCLIB недоступен", "Повторить")]
    [TestCase(LyricsFindResult.Disabled, "LyricsDisabled", "Поиск текстов выключен в настройках", "Включить")]
    public async Task TheOutcomesOfTheSearch_AreToldApart(LyricsFindResult result, string state, string title, string? action)
    {
        await using var shell = Playing();
        OpenFromMenu(shell);
        shell.Finder.Result = result;

        Press(shell, "LyricsEmptyAction");
        ShellHarness.PumpUntil(() => shell.Find<Control>(state) is not null);

        Assert.That(Texts(shell.Get<Control>(state)), Does.Contain(title));
        var button = shell.Find<Button>(state + "Action");
        Assert.That(button?.Content, Is.EqualTo(action), action is null ? "no button to search again" : "the action of the state");
        if (result == LyricsFindResult.Offline)
        {
            Assert.That(Texts(shell.Get<Control>(state)), Does.Contain("Текст можно будет найти, когда появится подключение"));
            shell.Finder.Result = LyricsFindResult.NotFound;
            Press(shell, button!.Name!);
            ShellHarness.PumpUntil(() => shell.Find<Control>("LyricsNotFound") is not null);
            Assert.That(shell.Finder.Asked, Has.Count.EqualTo(2), "«Повторить» asks again");
        }
    }

    [AvaloniaTest]
    public async Task WithLrclibSwitchedOff_TheScreenOffersToSwitchItOn_InsteadOfTheSearch()
    {
        var shell = ShellHarness.Create();
        await using var _ = shell;
        shell.Finder.IsEnabled = false;
        shell.StartAlbum();
        shell.OpenNowPlaying();

        OpenFromMenu(shell);

        Assert.That(Texts(shell.Get<Control>("LyricsDisabled")), Does.Contain("Поиск текстов выключен в настройках"));
        Assert.That(shell.Find<Control>("LyricsEmptyAction"), Is.Null, "no «Найти текст» while the service is off");

        Press(shell, "LyricsDisabledAction");
        ShellHarness.PumpUntil(() => shell.Find<Control>("LyricsEmpty") is not null);

        Assert.That(shell.Finder.IsEnabled, Is.True, "«Включить» switches LRCLIB on");
        Assert.That(shell.Get<Button>("LyricsEmptyAction").Content, Is.EqualTo("Найти текст"));
        Assert.That(shell.Finder.Asked, Is.Empty);
    }

    [AvaloniaTest]
    public async Task AnInstrumentalTrack_SaysSo_WithoutAButton()
    {
        var shell = ShellHarness.Create();
        await using var _ = shell;
        shell.Facts.Outcomes[1] = LyricsOutcome.Instrumental;
        shell.StartAlbum();
        shell.OpenNowPlaying();
        ShellHarness.Wait(TimeSpan.FromMilliseconds(50));
        Assert.That(shell.Get<Button>("LyricsButton").IsVisible, Is.False);

        OpenFromMenu(shell);

        Assert.That(Texts(shell.Get<Control>("LyricsInstrumental")), Does.Contain("Инструментальный трек"));
        Assert.That(shell.Find<Button>("LyricsInstrumentalAction"), Is.Null);
    }

    [AvaloniaTest]
    public async Task LyricsStoredByAPortion_WhileTheScreenSaysThereAreNone_ShowUp()
    {
        await using var shell = Playing();
        OpenFromMenu(shell);

        shell.Facts.Lyrics[1] = new LyricsText("Первая строка\nВторая строка", null);
        shell.Facts.RaiseLyricsChanged();
        ShellHarness.PumpUntil(() => shell.Find<Control>("LyricsLine1") is not null);

        Assert.That(shell.NowPlaying.Lyrics!.State, Is.EqualTo(LyricsScreenState.Text));
        Assert.That(shell.Finder.Asked, Is.Empty);
    }

    // Selection, «Поделиться», «назад»

    [AvaloniaTest]
    public async Task Back_EndsTheSelectionFirst_ThenClosesOnlyTheLyrics_AndTheFocusReturnsToTheButton()
    {
        await using var shell = Playing(new LyricsText(null, Synced));
        OpenFromButton(shell);
        var lyrics = shell.NowPlaying.Lyrics!;
        lyrics.StartSelection(1);
        shell.Click("LyricsLine2");
        shell.Click("LyricsLine3");
        Assert.Multiple(() =>
        {
            Assert.That(shell.Get<Control>("LyricsSelectionBar").IsEffectivelyVisible, Is.True);
            Assert.That(shell.Get<TextBlock>("LyricsSelected").Text, Is.EqualTo("Выбрано 3"));
            Assert.That(shell.Get<Button>("LyricsShare").Content, Is.EqualTo("Поделиться"));
            Assert.That(shell.Playback.Calls.Where(c => c.StartsWith("SeekTo")), Is.Empty, "a touch selects while lines are being selected");
        });

        Assert.That(shell.View.HandleBack(), Is.True);
        shell.Pump();
        Assert.Multiple(() =>
        {
            Assert.That(lyrics.IsSelecting, Is.False, "«назад» ends the selection");
            Assert.That(shell.NowPlaying.IsLyricsOpen, Is.True, "and the screen stays");
            Assert.That(shell.Get<Control>("LyricsSelectionBar").IsVisible, Is.False);
        });

        Assert.That(shell.View.HandleBack(), Is.True);
        shell.Pump();
        Assert.Multiple(() =>
        {
            Assert.That(shell.NowPlaying.IsLyricsOpen, Is.False, "the next «назад» closes the lyrics");
            Assert.That(shell.Shell.IsNowPlayingOpen, Is.True, "and only them");
            Assert.That(shell.Get<Button>("LyricsButton").IsFocused, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task TheMenuOfTheScreen_StartsTheSelectionWithoutAGesture()
    {
        await using var shell = Playing(new LyricsText(null, Synced));
        OpenFromButton(shell);

        shell.Click("LyricsMenuButton");
        Assert.That(shell.View.Sheets.IsOpen, Is.True, "the menu is a sheet over the screen");
        NowPlayingViewTests.ClickByName(shell, "Выбрать строки");
        shell.Pump();
        var lyrics = shell.NowPlaying.Lyrics!;
        Assert.Multiple(() =>
        {
            Assert.That(lyrics.IsSelecting, Is.True);
            Assert.That(lyrics.SelectedCount, Is.Zero);
            Assert.That(shell.Get<TextBlock>("LyricsSelected").Text, Is.EqualTo("Коснитесь нужных строк"), "what to do, not «Выбрано 0»");
            Assert.That(shell.Get<Button>("LyricsShare").IsVisible, Is.False, "nothing to share yet");
        });

        shell.Click("LyricsLine4");
        shell.Click("LyricsLine5");

        Assert.Multiple(() =>
        {
            Assert.That(lyrics.SelectedCount, Is.EqualTo(2));
            Assert.That(shell.Get<Button>("LyricsShare").IsVisible, Is.True);
            Assert.That(shell.Playback.Calls.Where(c => c.StartsWith("SeekTo")), Is.Empty);
            var selected = shell.Get<Button>("LyricsLine4");
            var label = (TextBlock)selected.Content!;
            Assert.That(label.TranslatePoint(default, selected)!.Value.X, Is.EqualTo(LyricsView.LinePadding).Within(.5),
                "the highlight has room inside, the text does not touch its edge");
            Assert.That(selected.Bounds.X, Is.EqualTo(shell.Get<Button>("LyricsLine0").Bounds.X), "and every line stays in line");
        });

        shell.Click("LyricsCancelSelection");
        Assert.That(lyrics.IsSelecting, Is.False);
    }

    [AvaloniaTest]
    public async Task AClipKeepsItsOwnHighlightUntilTheAlbumCopyPlays()
    {
        await using var shell = ShellHarness.Create();
        shell.Facts.Lyrics[1] = new LyricsText(null, Synced);
        shell.Playback.Catalogue.FileVersions[1] = ("101", 4000);
        shell.StartAlbum();
        shell.OpenNowPlaying();
        OpenFromButton(shell);
        shell.Playback.Engine.SeekTo(11_000);
        shell.Pump();
        ShellHarness.PumpUntil(() => shell.NowPlaying.Lyrics!.CurrentIndex == 0);

        shell.Playback.Catalogue.FileVersions[1] = ("102", 0);
        shell.Playback.Engine.OnLibraryChange(new([1], LibraryChangeKind.Updated) { PrimaryFilesChanged = true });
        shell.Pump();
        Assert.That(shell.Playback.State.LyricsOffsetMs, Is.EqualTo(4000));
        Assert.That(((TextBlock)shell.Get<Button>("LyricsLine0").Content!).Classes, Does.Contain("TextTitle2"));

        shell.StartAlbum();
        shell.Playback.Engine.SeekTo(11_000);
        shell.Pump();
        ShellHarness.PumpUntil(() => shell.NowPlaying.Lyrics!.CurrentIndex == 1);
        Assert.That(((TextBlock)shell.Get<Button>("LyricsLine1").Content!).Classes, Does.Contain("TextTitle2"));
        shell.NowPlaying.Lyrics!.Tap(1);
        Assert.That(shell.Playback.PositionMs, Is.EqualTo(10_000));
    }

    [AvaloniaTest]
    public async Task WhileLinesAreSelected_TheyStayWhereTheyAre_AndTheEndOfTheSelectionReturnsToTheCurrentLine()
    {
        await using var shell = Playing(new LyricsText(null, Synced));
        OpenFromButton(shell);
        var view = shell.Get<LyricsView>("Lyrics");
        var lyrics = shell.NowPlaying.Lyrics!;
        lyrics.StartSelection(1);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(400));
        shell.Pump();
        var before = view.Scroller.Offset.Y;

        shell.Playback.Engine.SeekTo(31_000);
        shell.Playback.Clock.Advance(PlaybackSession.PositionInterval);
        ShellHarness.PumpUntil(() => lyrics.CurrentIndex == 5);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(400));
        shell.Pump();
        Assert.That(view.Scroller.Offset.Y, Is.EqualTo(before).Within(.5), "the lines do not move under the finger");

        lyrics.ClearSelection();
        ShellHarness.PumpUntil(() => Math.Abs(view.Scroller.Offset.Y - before) > 1);
        Assert.That(view.Scroller.Offset.Y, Is.GreaterThan(before), "then the page follows the song again");
    }

    [AvaloniaTest]
    public async Task TheSixthLine_IsRefused_WithTheHint()
    {
        await using var shell = Playing(new LyricsText(null, Synced));
        OpenFromButton(shell);
        var lyrics = shell.NowPlaying.Lyrics!;
        lyrics.StartSelection(0);
        for (var i = 1; i <= 4; i++)
        {
            shell.Click("LyricsLine" + i);
        }

        shell.Click("LyricsLine5");

        Assert.Multiple(() =>
        {
            Assert.That(lyrics.SelectedCount, Is.EqualTo(5));
            Assert.That(lyrics.IsSelected(5), Is.False);
            Assert.That(shell.Get<TextBlock>("LyricsHint").IsEffectivelyVisible, Is.True);
            Assert.That(shell.Get<TextBlock>("LyricsHint").Text, Is.EqualTo("Можно выбрать до 5 строк"));
            Assert.That(shell.Announcer.Messages, Does.Contain("Можно выбрать до 5 строк"), "TalkBack hears the hint too");
        });

        shell.Playback.Clock.Advance(LyricsViewModel.HintDuration + TimeSpan.FromMilliseconds(10));
        ShellHarness.PumpUntil(() => lyrics.Hint is null);
        Assert.That(shell.Get<TextBlock>("LyricsHint").IsVisible, Is.False);

        // The edge of the run leaves it by a touch.
        shell.Click("LyricsLine4");
        Assert.That(lyrics.SelectedCount, Is.EqualTo(4));
    }

    // Plain lyrics

    [AvaloniaTest]
    public async Task PlainLyrics_AreLinesOfOneBrightness_ThatDoNotSeekOrFollow_AndCanBeSelectedAndShared()
    {
        await using var shell = Playing(new LyricsText("Первая строка\nВторая строка\n\nЧетвёртая строка", null));
        OpenFromButton(shell);
        var lyrics = shell.NowPlaying.Lyrics!;
        var view = shell.Get<LyricsView>("Lyrics");

        shell.Click("LyricsLine1");
        shell.Playback.Clock.Advance(PlaybackSession.PositionInterval);
        shell.Pump();

        Assert.Multiple(() =>
        {
            Assert.That(view.Lines, Has.Count.EqualTo(4), "every line is a control of its own");
            Assert.That(shell.Playback.Calls.Where(c => c.StartsWith("SeekTo")), Is.Empty, "a line without a time mark seeks nothing");
            Assert.That(shell.Get<Button>("LyricsReturn").IsVisible, Is.False, "no «Вернуться» for plain lyrics");
            Assert.That(lyrics.CurrentIndex, Is.EqualTo(-1), "no line is highlighted");
            Assert.That(view.Lines.OfType<Button>().Select(b => ((TextBlock)b.Content!).Classes.Contains("TextTitle2")), Is.All.False);
            Assert.That(view.Lines.OfType<Button>().Select(b => ActionMarker.LabelOf(AutomationProperties.GetAutomationId(b))), Is.All.Null, "nothing to announce as an action");
            Assert.That(shell.Get<Control>("LyricsLine2"), Is.Not.InstanceOf<Button>(), "the empty line between verses is room: no element to stop at");
            Assert.That(shell.Get<Control>("LyricsLine2").GetVisualDescendants().OfType<TextBlock>(), Is.Empty, "and no blank text for TalkBack");
        });

        lyrics.StartSelection(0);
        shell.Click("LyricsLine1");
        Assert.That(shell.Get<TextBlock>("LyricsSelected").Text, Is.EqualTo("Выбрано 2"));
        Assert.That(shell.Get<Button>("LyricsShare").IsVisible, Is.True);
    }

    [Test]
    public void TheEmptyLinesBetweenVerses_AreNotCounted_NorSelected_NorTheEdgeOfTheRun()
    {
        var share = new RecordingShare();
        var playback = new CoordinatorPlayback(1);
        using var session = new PlaybackSession(playback, new MemoryTrackInfo(playback.Catalogue), playback.Clock);
        using var lyrics = new LyricsViewModel(session,
            new LyricsState(LyricsOutcome.Plain, new LyricsText("Раз\nДва\n\nТри\nЧетыре\n\nПять\nШесть", null)), playback.Clock, share,
            trackId: 5, track: new PlaybackTrack(5, "Песня", null, Artist: "Группа"));

        lyrics.StartSelection(1);
        lyrics.Tap(3);
        Assert.That(lyrics.SelectedCount, Is.EqualTo(2), "three lines with words gave «Выбрано 4» before");

        lyrics.Tap(2);
        Assert.That(lyrics.SelectedCount, Is.EqualTo(2), "a touch on the empty line does nothing");

        lyrics.Tap(1);
        Assert.Multiple(() =>
        {
            Assert.That(lyrics.IsSelected(2), Is.False, "the run does not start on the empty line it uncovers");
            Assert.That(lyrics.SelectedCount, Is.EqualTo(1));
        });

        lyrics.Tap(0);
        Assert.That(lyrics.SelectedCount, Is.EqualTo(3));
        lyrics.Tap(6);
        Assert.That(lyrics.SelectedCount, Is.EqualTo(5), "five lines with words, two empty lines between them");
        lyrics.Tap(7);
        Assert.Multiple(() =>
        {
            Assert.That(lyrics.SelectedCount, Is.EqualTo(5));
            Assert.That(lyrics.IsSelected(7), Is.False, "a sixth line with words is refused");
        });

        Assert.That(lyrics.Share(), Is.True);
        Assert.That(share.Shared, Is.EqualTo(new[] { "Раз\nДва\n\nТри\nЧетыре\n\nПять\n\nГруппа · Песня" }), "the verses keep their break");
    }

    [Test]
    public void Share_OfPlainLyrics_SendsTheLinesWithTheArtistAndTheTitle()
    {
        var share = new RecordingShare();
        var playback = new CoordinatorPlayback(1);
        using var session = new PlaybackSession(playback, new MemoryTrackInfo(playback.Catalogue), playback.Clock);
        using var lyrics = new LyricsViewModel(session, new LyricsState(LyricsOutcome.Plain, new LyricsText("Раз\nДва\nТри", null)), playback.Clock, share,
            trackId: 5, track: new PlaybackTrack(5, "Группа крови", null, Artist: "Кино"));

        lyrics.BeginSelection();
        lyrics.Tap(0);
        lyrics.Tap(1);
        lyrics.Tap(2);

        Assert.That(lyrics.Share(), Is.True);
        Assert.That(share.Shared, Is.EqualTo(new[] { "Раз\nДва\nТри\n\nКино · Группа крови" }));
        Assert.That(lyrics.IsSelecting, Is.False, "sharing ends the selection");
    }

    // A track that does not play

    [Test]
    public void LyricsOfATrackThatDoesNotPlay_AreNotHighlighted_AndATouchOnATimedLineStartsItFromThere()
    {
        var playback = new CoordinatorPlayback(3);
        playback.StartAlbum();
        using var session = new PlaybackSession(playback, new MemoryTrackInfo(playback.Catalogue), playback.Clock);
        var started = new List<long>();
        using var lyrics = new LyricsViewModel(session, new LyricsState(LyricsOutcome.Synced, new LyricsText(null, "[00:05.00]Первая\n[02:05.00]Вторая")), playback.Clock, null,
            trackId: 3, track: new PlaybackTrack(3, "Трек 3", null, Artist: "Исполнитель"),
            playFrom: position =>
            {
                started.Add(position);
                return Task.CompletedTask;
            });

        Assert.Multiple(() =>
        {
            Assert.That(lyrics.IsCurrentTrack, Is.False);
            Assert.That(lyrics.CurrentIndex, Is.EqualTo(-1), "no highlight for a track that does not play");
            Assert.That(lyrics.ShowReturn, Is.False, "and no following");
        });

        lyrics.Tap(1);

        Assert.That(started, Is.EqualTo(new long[] { 125_000 }), "the track starts at 2:05");
        Assert.That(playback.Calls.Where(c => c.StartsWith("SeekTo")), Is.Empty, "the track that plays now is not seeked by the lyrics of another");
    }

    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public void DuringAnEpisodeOrAStation_TheLyricsOfTheTrackInTheQueueAreNotFollowed_AndALineDoesNotSeekThem(bool episode)
    {
        var playback = new CoordinatorPlayback(3);
        playback.StartAlbum();
        using var session = new PlaybackSession(playback, new MemoryTrackInfo(playback.Catalogue), playback.Clock);
        var started = new List<long>();
        using var lyrics = new LyricsViewModel(session, new LyricsState(LyricsOutcome.Synced, new LyricsText(null, "[00:00.00]Первая\n[02:05.00]Вторая")), playback.Clock, null,
            trackId: 1, playFrom: position =>
            {
                started.Add(position);
                return Task.CompletedTask;
            });
        Assert.That((lyrics.IsCurrentTrack, lyrics.CurrentIndex), Is.EqualTo((true, 0)));

        if (episode)
        {
            playback.Engine.StartEpisode(new("e1", 1, "Подкаст", "Выпуск", 0, 1_800_000, new("https://example.com/e.mp3"), "audio/mpeg", 0, 0, false, 10, null, false));
        }
        else
        {
            playback.Engine.StartRadio(new(PocketMusic.Core.InternetRadio.RadioSource.RadioBrowser, "uuid", "Станция", "http://s.example/live"));
        }

        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.That((lyrics.IsCurrentTrack, lyrics.IsPlaying, lyrics.CurrentIndex), Is.EqualTo((false, false, -1)));
        lyrics.Tap(1);
        Assert.That(playback.Calls.Where(c => c.StartsWith("SeekTo")), Is.Empty);
        Assert.That(started, Is.EqualTo(new long[] { 125_000 }));
    }

    [AvaloniaTest]
    public async Task ASeekOrAChangeOfTheQueueDoesNotReadTheCoverOfTheScreenAgain()
    {
        await using var shell = Playing(new LyricsText(null, Synced));
        OpenFromButton(shell);
        List<string?> changed = [];
        shell.NowPlaying.Lyrics!.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        shell.Playback.Engine.SeekTo(3_000);
        shell.Playback.Engine.Insert([3], next: false);
        shell.Pump();
        Assert.That(changed, Has.None.EqualTo(nameof(LyricsViewModel.Title)).And.None.EqualTo(nameof(LyricsViewModel.IsCurrentTrack)));

        shell.Playback.Engine.Pause();
        shell.Pump();
        Assert.That(changed.Count(name => name == nameof(LyricsViewModel.IsPlaying)), Is.EqualTo(1));
    }

    // A change of track under the open screen

    [AvaloniaTest]
    public async Task WhileTheLyricsOfTheNextTrackAreRead_TheScreenTurnsToItAtOnce_AndShowsNoLineOfThePreviousOne()
    {
        var shell = Playing(new LyricsText(null, Synced));
        await using var _ = shell;
        shell.Facts.Lyrics[2] = new LyricsText(null, "[00:01.00]Другая песня");
        OpenFromButton(shell);
        var gate = new TaskCompletionSource();
        shell.Facts.LyricsGate = gate;

        shell.Playback.Engine.Next();
        ShellHarness.PumpUntil(() => shell.NowPlaying.Lyrics?.TrackId == 2 && shell.Session.Current?.TrackId == 2);
        shell.Pump();

        Assert.Multiple(() =>
        {
            Assert.That(shell.NowPlaying.IsLyricsOpen, Is.True, "the screen does not close on its own");
            Assert.That(shell.NowPlaying.Lyrics!.State, Is.EqualTo(LyricsScreenState.Loading));
            Assert.That(shell.Find<Button>("LyricsLine0"), Is.Null, "the lines of the previous track are gone");
            Assert.That(shell.Find<Control>("LyricsEmpty"), Is.Null, "and «Текста нет» is not claimed before the read ends");
            Assert.That(shell.Get<TextBlock>("LyricsTitle").Text, Is.EqualTo("Трек 2"));
            Assert.That(shell.Get<Button>("LyricsButton").IsVisible, Is.False, "the button of the previous track does not linger");
        });

        gate.SetResult();
        ShellHarness.PumpUntil(() => shell.Find<Control>("LyricsLine0") is not null);
        Assert.That(shell.Get<Button>("LyricsLine0").GetVisualDescendants().OfType<TextBlock>().First().Text, Is.EqualTo("Другая песня"));
    }

    // TalkBack and large type

    [AvaloniaTest]
    public async Task EveryLine_IsAnElementWithItsText_ATimedLineNamesItsAction_AndFollowingMovesNoFocus()
    {
        await using var shell = Playing(new LyricsText(null, Synced));
        OpenFromButton(shell);
        var view = shell.Get<LyricsView>("Lyrics");
        var lines = view.Lines.OfType<Button>().ToList();
        lines[0].Focus();

        shell.Playback.Engine.SeekTo(21_000);
        shell.Playback.Clock.Advance(PlaybackSession.PositionInterval);
        ShellHarness.PumpUntil(() => shell.NowPlaying.Lyrics!.CurrentIndex == 3);
        shell.Pump();

        Assert.Multiple(() =>
        {
            Assert.That(lines.Select(l => AutomationProperties.GetName(l)), Is.EqualTo(new[] { "Первая", "Вторая", "Третья", "Четвёртая", "Пятая", "Шестая", "Седьмая" }));
            Assert.That(lines.Select(l => ActionMarker.LabelOf(AutomationProperties.GetAutomationId(l))), Is.All.EqualTo("Перемотать к строке"),
                "the Android host names the click action of the node with this label");
            Assert.That(lines[0].IsFocused, Is.True, "the change of the current line moves no focus");
            Assert.That(lines.Select(l => AutomationProperties.GetLiveSetting(l)), Is.All.EqualTo(AutomationLiveSetting.Off), "and is not announced");
            Assert.That(shell.Announcer.Messages, Is.Empty);
            Assert.That(((TextBlock)lines[3].Content!).Classes, Does.Contain("TextTitle2"));
            Assert.That(lines.Where((_, i) => i != 3).Select(l => ((TextBlock)l.Content!).Classes.Contains("TextTitle2")), Is.All.False, "only the line that was current and the one that is change");
        });
    }

    [AvaloniaTest]
    public async Task ADragOnATouchScreen_StopsFollowing_AndThreeSecondsAfterItEndsFollowingResumes()
    {
        await using var shell = Playing(new LyricsText(null, Synced));
        OpenFromButton(shell);
        var view = shell.Get<LyricsView>("Lyrics");
        var model = shell.NowPlaying.Lyrics!;
        var content = (Control)view.Scroller.Presenter!;

        // On Android the scroll gesture takes the pointer: the release goes to the gesture, never to the lines or the scroller.
        content.RaiseEvent(new Avalonia.Input.ScrollGestureEventArgs(1, new Vector(0, 60)));
        shell.Pump();
        Assert.Multiple(() =>
        {
            Assert.That(model.Follow.IsFollowing, Is.False, "the drag stops following");
            Assert.That(shell.Get<Button>("LyricsReturn").IsVisible, Is.True, "and shows «Вернуться»");
        });

        shell.Playback.Clock.Advance(TimeSpan.FromSeconds(10));
        shell.Pump();
        Assert.That(model.Follow.IsFollowing, Is.False, "the finger is still on the lyrics");

        content.RaiseEvent(new Avalonia.Input.ScrollGestureEndedEventArgs(1));
        shell.Playback.Clock.Advance(LyricsFollowState.ResumeAfter - TimeSpan.FromMilliseconds(100));
        shell.Pump();
        Assert.That(model.Follow.IsFollowing, Is.False, "not before three seconds");

        shell.Playback.Clock.Advance(TimeSpan.FromMilliseconds(200));
        ShellHarness.PumpUntil(() => !shell.Get<Button>("LyricsReturn").IsVisible);
        Assert.That(model.Follow.IsFollowing, Is.True, "three seconds without touches return to the current line");
    }

    [AvaloniaTest]
    public async Task AtDoubleFontSize_LongLinesWrap_AndTheCurrentLineStandsWholeBelowTheFade()
    {
        var shell = ShellHarness.Create(fontScale: 2);
        await using var _ = shell;
        var longLine = string.Join(' ', Enumerable.Repeat("очень длинная строка песни", 12));
        shell.Facts.Lyrics[1] = new LyricsText(null, string.Join('\n', Enumerable.Range(0, 8).Select(i => $"[00:{i * 5:00}.00]{longLine} {i}")));
        shell.StartAlbum();
        shell.OpenNowPlaying();
        OpenFromButton(shell);
        var view = shell.Get<LyricsView>("Lyrics");

        shell.Playback.Engine.SeekTo(21_000);
        shell.Playback.Clock.Advance(PlaybackSession.PositionInterval);
        ShellHarness.PumpUntil(() => shell.NowPlaying.Lyrics!.CurrentIndex == 4);
        ShellHarness.Wait(TimeSpan.FromMilliseconds(100));
        shell.Pump();

        var line = shell.Get<Button>("LyricsLine4");
        var label = (TextBlock)line.Content!;
        var top = line.TranslatePoint(default, view.Scroller)!.Value.Y;
        Assert.Multiple(() =>
        {
            Assert.That(label.TextWrapping, Is.EqualTo(Avalonia.Media.TextWrapping.Wrap));
            Assert.That(label.TextTrimming, Is.EqualTo(Avalonia.Media.TextTrimming.None), "nothing is cut off");
            Assert.That(line.Bounds.Height, Is.GreaterThan(view.Scroller.Viewport.Height / 3), "the line is taller than what fits above a third of the height");
            Assert.That(top, Is.GreaterThanOrEqualTo(LyricsView.FadeHeight - 0.5), "so it stands lower: its first words are not under the fade");
            Assert.That(top, Is.LessThanOrEqualTo(view.Scroller.Viewport.Height / 3));
        });
    }
}
