using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Library;
using PocketMusic.Core.Lyrics;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Presentation.Color;
using PocketMusic.Onboarding;
using PocketMusic.Player;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Shell;

/// <summary>
/// The parts of the shell that run without a window: gestures, routes, the first run, lyrics, texts.
/// </summary>
public sealed class ShellLogicTests
{
    [TestCase("mp3", 320, "MP3 320")]
    [TestCase("aac", 256, "AAC 256")]
    [TestCase("opus", 158, "Opus 160")]
    [TestCase("vorbis", 192, "Vorbis 192")]
    [TestCase("flac", 900, "FLAC")]
    [TestCase("alac", null, "FLAC")]
    [TestCase("AIFF", 1411, "FLAC")]
    [TestCase("WV", 900, "FLAC")]
    public void FormatLabel_NamesTheCodecAndRoundsTheBitrate(string codec, int? bitrate, string expected)
    {
        Assert.That(FormatLabel.Of(codec, bitrate), Is.EqualTo(expected));
    }

    [Test]
    public void DoubleTap_CountsOnlyCloseAndQuickTaps()
    {
        var taps = new DoubleTapDetector(TimeSpan.FromMilliseconds(300), slop: 24);
        Assert.Multiple(() =>
        {
            Assert.That(taps.Tap(100, 100, TimeSpan.FromMilliseconds(0)), Is.False);
            Assert.That(taps.Tap(110, 105, TimeSpan.FromMilliseconds(200)), Is.True, "second tap close in time and place");
            Assert.That(taps.Tap(100, 100, TimeSpan.FromMilliseconds(1000)), Is.False, "a pair resets");
            Assert.That(taps.Tap(100, 100, TimeSpan.FromMilliseconds(1400)), Is.False, "too slow");
            Assert.That(taps.Tap(160, 100, TimeSpan.FromMilliseconds(1500)), Is.False, "too far");
        });
    }

    [TestCase(-160, TrackSwipe.Next)]
    [TestCase(160, TrackSwipe.Previous)]
    [TestCase(-60, TrackSwipe.None)]
    public void TrackSwipe_ThirtyPercentSwitchesTheTrack(double dx, TrackSwipe expected)
    {
        var swipe = new TrackSwipeTracker(.3);
        var now = TimeSpan.Zero;
        swipe.Start(200, 20, 400, now);
        for (var i = 1; i <= 10; i++)
        {
            swipe.Move(200 + dx * i / 10, 20, now += TimeSpan.FromMilliseconds(50));
        }

        Assert.That(swipe.Release(200 + dx, 20, now += TimeSpan.FromMilliseconds(50)), Is.EqualTo(expected));
    }

    [Test]
    public void TrackSwipe_AVerticalMovementDoesNothing()
    {
        var swipe = new TrackSwipeTracker(.3);
        swipe.Start(200, 20, 400, TimeSpan.Zero);
        swipe.Move(205, 80, TimeSpan.FromMilliseconds(50));
        swipe.Move(210, 200, TimeSpan.FromMilliseconds(100));
        Assert.That(swipe.Release(210, 200, TimeSpan.FromMilliseconds(150)), Is.EqualTo(TrackSwipe.None));
    }

    [Test]
    public void TrackSwipe_AFastFlingBelowTheThresholdSwitches_ASlowDragDoesNot()
    {
        var fast = new TrackSwipeTracker(.3, 1000);
        fast.Start(300, 100, 312, TimeSpan.Zero);
        fast.Move(280, 100, TimeSpan.FromMilliseconds(10));
        fast.Move(253, 100, TimeSpan.FromMilliseconds(20));
        var flung = fast.Release(253, 100, TimeSpan.FromMilliseconds(30));

        var slow = new TrackSwipeTracker(.3, 1000);
        slow.Start(300, 100, 312, TimeSpan.Zero);
        var now = TimeSpan.Zero;
        for (var i = 1; i <= 10; i++)
        {
            slow.Move(300 - 6.24 * i, 100, now += TimeSpan.FromMilliseconds(100));
        }

        var dragged = slow.Release(300 - 62.4, 100, now + TimeSpan.FromMilliseconds(100));
        Assert.Multiple(() =>
        {
            Assert.That(flung, Is.EqualTo(TrackSwipe.Next), "15 % at more than 1000 dp/s");
            Assert.That(dragged, Is.EqualTo(TrackSwipe.None), "20 % slowly");
        });
    }

    [Test]
    public void TrackSwipe_AStartInASystemGestureAreaIsIgnored()
    {
        var insets = new FixedGestureInsets(new GestureInsets(24, 0, 24, 32));
        var exclusion = new SystemGestureExclusion(insets, () => (400, 800));
        var swipe = new TrackSwipeTracker(.3);
        swipe.Start(5, 300, 400, TimeSpan.Zero, exclusion, 5, 300);
        swipe.Move(200, 300, TimeSpan.FromMilliseconds(50));
        var fromEdge = swipe.Release(300, 300, TimeSpan.FromMilliseconds(100));

        swipe.Start(40, 300, 400, TimeSpan.Zero, exclusion, 40, 300);
        swipe.Move(300, 300, TimeSpan.FromMilliseconds(50));
        var inside = swipe.Release(340, 300, TimeSpan.FromMilliseconds(100));

        insets.Current = new GestureInsets(48, 0, 48, 32);
        Assert.Multiple(() =>
        {
            Assert.That(fromEdge, Is.EqualTo(TrackSwipe.None));
            Assert.That(inside, Is.EqualTo(TrackSwipe.Previous));
            Assert.That(exclusion.Contains(40, 300), Is.True, "a wider back gesture area is excluded too");
            Assert.That(exclusion.Contains(200, 790), Is.True, "the home gesture area");
            Assert.That(exclusion.Contains(200, 300), Is.False);
        });
    }

    [Test]
    public void QueueDrag_FifthToSecondPassesThreeNeighbours()
    {
        var drag = new QueueDragTracker();
        drag.Start(4, 4 * 56 + 28, 56, 10);
        var ticks = 0;
        for (var y = 4 * 56 + 28; y >= 56 + 28; y -= 8)
        {
            ticks += drag.Move(y);
        }

        var moved = drag.Release();
        drag.Start(4, 4 * 56 + 28, 56, 10);
        drag.Move(56);
        drag.Cancel();
        Assert.Multiple(() =>
        {
            Assert.That(ticks, Is.EqualTo(3));
            Assert.That(moved, Is.EqualTo((4, 1)));
            Assert.That(drag.Release(), Is.Null, "a cancelled drag commits nothing");
            Assert.That(QueueDragTracker.AutoScrollSpeed(790, 800), Is.GreaterThan(QueueDragTracker.AutoScrollSpeed(750, 800)));
            Assert.That(QueueDragTracker.AutoScrollSpeed(400, 800), Is.Zero);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void MiniPlayerTint_KeepsThePrimaryTextReadableWithAnyAccent(bool dark)
    {
        var surface = dark ? Rgb.FromBytes(0x14, 0x16, 0x1B) : Rgb.FromBytes(0xF4, 0xF5, 0xF7);
        var text = dark ? Rgb.FromBytes(0xF2, 0xF3, 0xF5) : Rgb.FromBytes(0x11, 0x13, 0x18);

        // The lightest and the darkest accents there can be, and the defaults.
        foreach (var accent in new[] { new Rgb(1, 1, 1), new Rgb(0, 0, 0), AccentResolver.Default(true), AccentResolver.Default(false) })
        {
            Assert.That(text.Contrast(MiniPlayerTint.Of(surface, accent)), Is.GreaterThanOrEqualTo(4.5), accent.ToString());
        }
    }

    [Test]
    public void BackRouter_EachLayerByItself_InTheOrderOfTheRoute()
    {
        var open = new HashSet<string>();
        var handled = new List<string>();
        var names = new[]
        {
            BackRouter.Keyboard, BackRouter.Modal, BackRouter.Onboarding, BackRouter.Mode, BackRouter.NowPlaying, BackRouter.TabStack,
            BackRouter.TabRoot, BackRouter.Exit,
        };
        var router = new BackRouter(names.Select(name => new BackLayer(name, () => open.Contains(name), () =>
        {
            handled.Add(name);
            open.Remove(name);
        })));

        foreach (var name in names)
        {
            open.Add(name);
            Assert.That(router.Handle(), Is.EqualTo(name));
        }

        Assert.That(router.Handle(), Is.Null, "nothing open: the system takes it");
        open.UnionWith([BackRouter.Keyboard, BackRouter.Modal, BackRouter.NowPlaying]);
        var first = router.Handle();
        var second = router.Handle();
        Assert.Multiple(() =>
        {
            Assert.That(handled.Take(names.Length), Is.EqualTo(names));
            Assert.That(first, Is.EqualTo(BackRouter.Keyboard), "the keyboard goes before the sheet");
            Assert.That(second, Is.EqualTo(BackRouter.Modal), "two quick events close two layers, the sheet before «Сейчас играет»");
            Assert.That(open, Is.EquivalentTo(new[] { BackRouter.NowPlaying }));
        });
    }

    [Test]
    public void ModeRegistry_TheLastModeExitsFirst()
    {
        var modes = new ModeRegistry();
        var exited = new List<string>();
        using var selection = modes.Enter(() => exited.Add("selection"));
        var search = modes.Enter(() => exited.Add("search"));
        Assert.That(modes.ExitTop(), Is.True);
        Assert.That(exited, Is.EqualTo(new[] { "search" }));
        search.Dispose();
        Assert.That(modes.HasActive, Is.True);
        selection.Dispose();
        Assert.That(modes.HasActive, Is.False);
    }

    [Test]
    public void TabStack_PushPopAndToTheRoot()
    {
        var root = Page("root");
        var stack = new TabStack(root);
        var changes = new List<StackChange>();
        stack.Changed += changes.Add;
        var artist = Page("artist");
        var album = Page("album");
        stack.Push(artist);
        stack.Push(album);
        album.GetOrCreateView();
        Assert.That(stack.Top, Is.SameAs(album));
        Assert.That(stack.Pop(), Is.True);
        Assert.That(album.View, Is.Null, "a popped page lets its view go");
        stack.Push(album);
        Assert.That(stack.PopToRoot(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(stack.Top, Is.SameAs(root));
            Assert.That(stack.CanPop, Is.False);
            Assert.That(stack.Pop(), Is.False);
            Assert.That(stack.PopToRoot(), Is.False);
            Assert.That(changes.Select(c => c.Kind), Is.EqualTo(new[]
            {
                StackChangeKind.Push, StackChangeKind.Push, StackChangeKind.Pop, StackChangeKind.Push, StackChangeKind.PopToRoot,
            }));
        });

        static ShellPage Page(string name) => new(name, _ => new Avalonia.Controls.Panel());
    }

    [TestCase(true, true, new[] { OnboardingStep.Access, OnboardingStep.Restore, OnboardingStep.Folders, OnboardingStep.Done })]
    [TestCase(false, true, new[] { OnboardingStep.Access, OnboardingStep.Folders, OnboardingStep.Done })]
    [TestCase(true, false, new[] { OnboardingStep.Access, OnboardingStep.Restore, OnboardingStep.Done })]
    [TestCase(false, false, new[] { OnboardingStep.Access, OnboardingStep.Done })]
    public void Onboarding_StepsWithAndWithoutACopyAndFolders(bool backup, bool folders, OnboardingStep[] expected)
    {
        var settings = new MemorySettings();
        var conditions = new Conditions { Access = true };
        var onboarding = new OnboardingCoordinator(settings, conditions);
        var seen = new List<OnboardingStep> { onboarding.Current };
        onboarding.Changed += () => seen.Add(onboarding.Current);

        // Access granted: the next steps appear when their probes find a copy or folders.
        conditions.Access = false;
        conditions.Restore = backup;
        conditions.Folders = folders;
        onboarding.Refresh();
        conditions.Restore = false;
        onboarding.Refresh();
        conditions.Folders = false;
        conditions.IsSettled = true;
        onboarding.Refresh();

        Assert.That(seen, Is.EqualTo(expected));
        Assert.That(settings.Get(OnboardingCoordinator.StepKey), Is.EqualTo(nameof(OnboardingStep.Done)));
    }

    [Test]
    public void Onboarding_AnInterruptedRunGoesOnFromTheUnfinishedStep_AFinishedRunShowsNothing()
    {
        var settings = new MemorySettings();
        var conditions = new Conditions { Access = true };
        var first = new OnboardingCoordinator(settings, conditions);
        conditions.Access = false;
        conditions.Folders = true;
        first.Refresh();
        Assert.That(first.Current, Is.EqualTo(OnboardingStep.Folders));

        // The app was closed on «Где музыка»: the access step is not repeated.
        var second = new OnboardingCoordinator(settings, conditions);
        Assert.That(second.Current, Is.EqualTo(OnboardingStep.Folders));
        conditions.Folders = false;
        conditions.IsSettled = true;
        second.Refresh();

        var third = new OnboardingCoordinator(settings, new Conditions { Access = true, Folders = true });
        Assert.Multiple(() =>
        {
            Assert.That(second.Current, Is.EqualTo(OnboardingStep.Done));
            Assert.That(third.Current, Is.EqualTo(OnboardingStep.Done), "a finished first run shows no steps");
            Assert.That(third.IsActive, Is.False);
            Assert.That(third.Back(), Is.EqualTo(OnboardingBack.NotHandled));
        });
    }

    [Test]
    public void Onboarding_AccessGrantedBeforehand_TheFirstStepIsSkipped()
    {
        var onboarding = new OnboardingCoordinator(new MemorySettings(), new Conditions { Restore = true });
        Assert.That(onboarding.Current, Is.EqualTo(OnboardingStep.Restore));
    }

    [Test]
    public void Onboarding_BackGoesToThePreviousStep_OnTheFirstItMovesToTheBackground()
    {
        var conditions = new Conditions { Access = true, Restore = true, Folders = true, Revisit = true };
        var onboarding = new OnboardingCoordinator(new MemorySettings(), conditions);
        Assert.That(onboarding.Back(), Is.EqualTo(OnboardingBack.MoveToBack));
        onboarding.CompleteCurrent();
        Assert.That(onboarding.Current, Is.EqualTo(OnboardingStep.Restore));
        onboarding.CompleteCurrent();
        Assert.That(onboarding.Current, Is.EqualTo(OnboardingStep.Folders));
        Assert.That(onboarding.Back(), Is.EqualTo(OnboardingBack.Previous));
        Assert.That(onboarding.Current, Is.EqualTo(OnboardingStep.Restore));

        // An answered step cannot be shown again: then «назад» moves the app to the background.
        conditions.Revisit = false;
        Assert.That(onboarding.Back(), Is.EqualTo(OnboardingBack.MoveToBack));
    }

    [Test]
    public void Lrc_ParsesStampsSeveralStampsAnOffsetAndSkipsGarbage()
    {
        var lines = LrcParser.Parse("""
            [ar:Someone]
            [offset:+500]
            [00:01.00]Первая
            [00:05.50][00:20.25]Припев
            garbage line
            [00:99.00]bad seconds
            [01:02.123]Третья
            """);
        Assert.Multiple(() =>
        {
            Assert.That(lines.Select(l => l.Text), Is.EqualTo(new[] { "Первая", "Припев", "Припев", "Третья" }));
            Assert.That(lines[0].Time, Is.EqualTo(TimeSpan.FromMilliseconds(500)), "offset +500 shows the lines earlier");
            Assert.That(lines[1].Time, Is.EqualTo(TimeSpan.FromMilliseconds(5000)));
            Assert.That(lines[2].Time, Is.EqualTo(TimeSpan.FromMilliseconds(19750)));
            Assert.That(lines[3].Time, Is.EqualTo(TimeSpan.FromMilliseconds(61623)));
            Assert.That(LrcParser.CurrentIndex(lines, TimeSpan.FromSeconds(6)), Is.EqualTo(1));
            Assert.That(LrcParser.CurrentIndex(lines, TimeSpan.Zero), Is.EqualTo(-1));
            Assert.That(LrcParser.IsSynced("just words\nmore words"), Is.False);
        });
    }

    [Test]
    public void LyricsFollow_ManualScrollStopsFollowing_ThreeSecondsOrReturnResume()
    {
        var clock = new FakeTimeProvider();
        using var follow = new LyricsFollowState(clock);
        follow.Touched();
        Assert.That(follow.IsFollowing, Is.False);
        clock.Advance(TimeSpan.FromSeconds(2));
        follow.Touched();
        clock.Advance(TimeSpan.FromSeconds(2.5));
        Assert.That(follow.IsFollowing, Is.False, "every touch restarts the three seconds");
        clock.Advance(TimeSpan.FromSeconds(0.6));
        Assert.That(follow.IsFollowing, Is.True);
        follow.Touched();
        follow.Return();
        Assert.That(follow.IsFollowing, Is.True, "«Вернуться» returns at once");
    }

    [Test]
    public void LyricsFollow_AHeldFingerStopsFollowing_ForAsLongAsItStays()
    {
        var clock = new FakeTimeProvider();
        using var follow = new LyricsFollowState(clock);
        follow.Touched();
        follow.Held();
        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.That(follow.IsFollowing, Is.False, "the earlier three seconds do not run out under a finger");
        follow.Touched();
        clock.Advance(LyricsFollowState.ResumeAfter);
        Assert.That(follow.IsFollowing, Is.True);
    }

    [Test]
    public void LyricsSelection_UpToFiveLines_TheSixthIsNotSelected()
    {
        var selection = new LyricsSelection();
        selection.Start(3);
        Assert.Multiple(() =>
        {
            Assert.That(selection.ExtendTo(7), Is.True);
            Assert.That(selection.Count, Is.EqualTo(LyricsSelection.MaxLines));
            Assert.That(selection.ExtendTo(8), Is.False);
            Assert.That(selection.Contains(8), Is.False);
            Assert.That(selection.Count, Is.EqualTo(5));
        });
    }

    [Test]
    public void TimerTexts_RoundUpAndTrack()
    {
        Assert.Multiple(() =>
        {
            Assert.That(PlaybackTexts.Timer(SleepState.Off), Is.EqualTo("Таймер"));
            Assert.That(PlaybackTexts.Timer(new SleepState(SleepChoice.Minutes30, TimeSpan.FromMinutes(27.2))), Is.EqualTo("28 мин"));
            Assert.That(PlaybackTexts.Timer(new SleepState(SleepChoice.EndOfTrack, null)), Is.EqualTo("Трек"));
        });
    }

    [Test]
    public void TrackInfo_ThreeSetsOfData()
    {
        var details = new TrackFileDetails(1, "/music/A/01.flac", 30 * 1024 * 1024, 1_700_000_000_000, "share", "flac", "FLAC", 900, 44100, 16, 2, -6.1, -7.2);
        var album = TrackInfo.Build(details, new LoudnessInfo(LoudnessBasis.Album, -7.2), LoudnessMode.Auto);
        var noTags = TrackInfo.Build(details with { TrackGainDb = null, AlbumGainDb = null }, null, LoudnessMode.Auto);
        var unavailable = TrackInfo.Build(details, new LoudnessInfo(LoudnessBasis.Unavailable), LoudnessMode.Auto);
        string Loudness(TrackInfo info) => info.Loudness.Single(line => line.Label == "Применено").Value;
        Assert.Multiple(() =>
        {
            Assert.That(Loudness(album), Is.EqualTo("По альбому, применено −7,2 дБ"));
            Assert.That(Loudness(noTags), Is.EqualTo("Нет данных, усиление не применяется"));
            Assert.That(Loudness(unavailable), Is.EqualTo("Выравнивание громкости недоступно"));
            Assert.That(album.File.Select(l => l.Value), Does.Contain("01.flac").And.Contain("/music/A"));
            Assert.That(album.Format.Select(l => l.Value), Does.Contain("FLAC").And.Contain("44,1 кГц").And.Contain("стерео"));
        });
    }

    [Test]
    public void TrackInfo_AnotherTrack_ShowsItsTagsButNoAppliedGain()
    {
        var details = new TrackFileDetails(1, "/music/A/01.flac", 1024, 1_700_000_000_000, null, "flac", "FLAC", 900, 44100, 16, 2, -6.1, null);

        var other = TrackInfo.Build(details, null, LoudnessMode.Auto);

        Assert.Multiple(() =>
        {
            Assert.That(other.Loudness.Select(l => l.Label), Does.Not.Contain("Применено"), "the gain is applied only to what plays");
            Assert.That(other.Loudness.Single(l => l.Label == "Трек").Value, Is.EqualTo("−6,1 дБ"));
            Assert.That(other.Loudness.Single(l => l.Label == "Альбом").Value, Is.EqualTo("нет данных"));
        });
    }

    [Test]
    public void Texts_TabsAndTheQueue()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ShellTexts.TabName("Поиск", 2, 3), Is.EqualTo("Поиск, вкладка, 2 из 3"));
            Assert.That(ShellTexts.QueueIncrement(12), Is.EqualTo("+12 в очереди"));
            Assert.That(ShellTexts.FromSource(new QueueSource(PlaybackSurfaces.Album, "1", "Дорога")), Is.EqualTo("Из альбома „Дорога“"));
            Assert.That(ShellTexts.OutputName(new OutputDevice(OutputKind.Bluetooth)), Is.EqualTo("Вывод звука: Bluetooth"));
            Assert.That(ShellTexts.FavoritesCard(124), Is.EqualTo("Любимое · 124 трека"));
            Assert.That(ShellTexts.SavedTo("Дорога"), Is.EqualTo("Сохранено в „Дорога“"));
        });
    }

    [Test]
    public void HeadingMarker_MarksHeadingsWithoutAnIdOfTheirOwn()
    {
        var heading = new Avalonia.Controls.TextBlock { Name = "Title" };
        var named = new Avalonia.Controls.TextBlock();
        Avalonia.Automation.AutomationProperties.SetAutomationId(named, "own");
        HeadingMarker.Mark(heading, 1);
        HeadingMarker.Mark(named, 2);
        var marked = Avalonia.Automation.AutomationProperties.GetAutomationId(heading);
        HeadingMarker.Mark(heading, 0);
        Assert.Multiple(() =>
        {
            Assert.That(HeadingMarker.IsMarked(marked), Is.True);
            Assert.That(Avalonia.Automation.AutomationProperties.GetAutomationId(named), Is.EqualTo("own"));
            Assert.That(Avalonia.Automation.AutomationProperties.GetAutomationId(heading), Is.Null);
            Assert.That(HeadingMarker.IsMarked("Title"), Is.False);
        });
    }

    private sealed class Conditions : IOnboardingConditions
    {
        public bool Access { get; set; }

        public bool Restore { get; set; }

        public bool Folders { get; set; }

        public bool Revisit { get; set; }

        public bool IsSettled { get; set; }

        public bool IsPending(OnboardingStep step) => step switch
        {
            OnboardingStep.Access => Access,
            OnboardingStep.Restore => Restore,
            OnboardingStep.Folders => Folders,
            _ => false,
        };

        public bool CanRevisit(OnboardingStep step) => Revisit;
    }

    private sealed class FixedGestureInsets(GestureInsets insets) : ISystemGestureInsets
    {
        public GestureInsets Current { get; set; } = insets;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }
    }
}
