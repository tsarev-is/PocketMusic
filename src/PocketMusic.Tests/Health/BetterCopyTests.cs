using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.VisualTree;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Health;
using static PocketMusic.Tests.Settings.SettingsViewTests;

namespace PocketMusic.Tests.Health;

/// <summary>
/// The choice of candidates of «Найти копию лучше» by «Решение о замене», and its sheet.
/// </summary>
public sealed class BetterCopyTests
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>();

    private static CopyCandidate Candidate(string source, string id, string codec, double kbps, string? version = null, bool album = false) =>
        new(CandidateRef.FromSource(source, id), source, new QualityFacts(codec, kbps) { Evidence = QualityEvidence.Declared, LinkedAlbumTrack = album },
            version);

    [Test]
    public void TheSheetAndTheCheckPreferTheSmallestCopyThatReachesTheGoal_KnownBytesFirst()
    {
        var mp3 = Candidate("Soulseek", "a", "mp3", 320) with { SizeBytes = 5_000_000 };
        var opus = Candidate("YouTube Music", "b", "opus", 160);
        var choices = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), "original", [opus, mp3], None, QualityGoal.Standard, 300_000);

        Assert.Multiple(() =>
        {
            Assert.That(choices.Offered.Select(c => c.Candidate.Source), Is.EqualTo(new[] { "Soulseek", "YouTube Music" }),
                "5 MB the peer tells before the 6 MB an Opus 160 of five minutes takes");
            Assert.That(choices.Best(null, QualityGoal.Standard)?.Candidate.Source, Is.EqualTo("Soulseek"), "the check in the background takes the same");
        });
    }

    [Test]
    public void OfEqualCopiesTheSmallestStays_WhereverItCame()
    {
        var large = Candidate("Soulseek", "large", "mp3", 320) with { SizeBytes = 12_000_000 };
        var small = Candidate("Soulseek", "small", "mp3", 320) with { SizeBytes = 9_000_000 };
        var choices = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), "original", [large, small], None, QualityGoal.Standard, 300_000);

        Assert.Multiple(() =>
        {
            Assert.That(choices.Offered.Select(c => c.Candidate.Ref.Key), Is.EqualTo(new[] { small.Ref.Key }), "one row of the source and the quality");
            Assert.That(choices.Best(null, QualityGoal.Standard)?.Candidate.SizeBytes, Is.EqualTo(9_000_000));
        });
    }

    [Test]
    public void BetterCopiesAreOfferedWithTheirReason()
    {
        var choices = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), "original",
            [Candidate("Soulseek", "a", "mp3", 320), Candidate("YouTube Music", "b", "opus", 151)], None);

        Assert.Multiple(() =>
        {
            Assert.That(choices.State, Is.EqualTo(BetterCopyState.Offered));
            Assert.That(choices.Offered.Select(c => (c.Candidate.Source, c.Decision.Outcome)), Is.EqualTo(new[]
            {
                ("YouTube Music", ReplacementOutcome.Gain), ("Soulseek", ReplacementOutcome.Gain),
            }), "of the copies that reach the goal the smallest first");
            Assert.That(choices.Offered[1].Decision.Reason, Is.EqualTo("качество выше: MP3 320 вместо 128"));
        });
    }

    [Test]
    public void ACopyThatReachesTheTargetSoundsGoodAndKeepsTheOthersFolded()
    {
        var tie = BetterCopyChoices.Choose(new QualityFacts("mp3", 320), null, [Candidate("Soulseek", "a", "aac", 256)], None);
        var flac = BetterCopyChoices.Choose(new QualityFacts("mp3", 320), null, [Candidate("Soulseek", "a", "flac", 900)], None);

        Assert.Multiple(() =>
        {
            Assert.That((tie.State, flac.State), Is.EqualTo((BetterCopyState.AlreadyGood, BetterCopyState.AlreadyGood)));
            Assert.That(tie.Offered.Concat(flac.Offered), Is.Empty);
            Assert.That(tie.Others.Single().Decision.Outcome, Is.EqualTo(ReplacementOutcome.Tie), "no mark «лучше»");
        });
    }

    [Test]
    public void NextToOpusAnMp3320IsOffered_AFlacOnlyWithoutIt_EqualCopiesOnce()
    {
        var choices = BetterCopyChoices.Choose(new QualityFacts("opus", 132), null, [Candidate("Soulseek", "a", "mp3", 320),
            Candidate("Soulseek", "b", "mp3", 320), Candidate("Soulseek", "c", "flac", 900), Candidate("YouTube Music", "d", "opus", 160)], None);
        var flac = BetterCopyChoices.Choose(new QualityFacts("opus", 132), null, [Candidate("Soulseek", "c", "flac", 900),
            Candidate("YouTube Music", "d", "opus", 160)], None);

        Assert.Multiple(() =>
        {
            Assert.That(choices.State, Is.EqualTo(BetterCopyState.Offered));
            Assert.That(choices.Offered.Select(c => c.Candidate.Ref.Key), Is.EqualTo(new[] { "Soulseek:a" }));
            Assert.That(choices.Others.Select(c => c.Candidate.Ref.Key), Is.EqualTo(new[] { "Soulseek:b", "Soulseek:c", "YouTube Music:d" }));
            Assert.That(flac.Offered.Select(c => c.Candidate.Ref.Key), Is.EqualTo(new[] { "Soulseek:c" }), "no lossy copy reaches the goal");
        });
    }

    [TestCase("original", "live", 0)]
    [TestCase("original", null, 1)]
    [TestCase("unknown", "live", 1)]
    public void AnotherVersionOfTheRecordingIsNotOffered(string current, string? candidate, int offered)
    {
        var choices = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), current, [Candidate("YouTube", "a", "mp3", 320, candidate)], None);

        Assert.That(choices.Offered, Has.Count.EqualTo(offered));
    }

    [Test]
    public void TheAlbumTrackFixesTheSoundOfAClipAndAWeakerGainIsBelowTheTarget()
    {
        var clip = BetterCopyChoices.Choose(new QualityFacts("opus", 160) { FromClip = true }, null,
            [Candidate("YouTube Music", "album", "opus", 130, album: true)], None);
        var weak = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), null, [Candidate("SoundCloud", "m", "mp3", 192)], None);
        var worse = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), null, [Candidate("SoundCloud", "m", "mp3", 96)], None);

        Assert.Multiple(() =>
        {
            Assert.That(clip.Offered.Single().Decision.Reason, Is.EqualTo("альбомная версия вместо звука из клипа"));
            Assert.That(weak.Offered.Single().BelowTarget, Is.True, "«лучше, но ниже цели»");
            Assert.That(worse.State, Is.EqualTo(BetterCopyState.NoneBetter));
        });
    }

    [Test]
    public void ARefusedCandidateIsFoldedAndNotOffered()
    {
        var refused = Candidate("Soulseek", "a", "mp3", 320);
        var choices = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), null, [refused], new HashSet<string> { refused.Ref.Key });

        Assert.Multiple(() =>
        {
            Assert.That(choices.Offered, Is.Empty);
            Assert.That(choices.Rejected.Single().Candidate, Is.EqualTo(refused));
        });
    }

    [AvaloniaTest]
    [TestCase(RejectionReason.Owner, "Вы отклонили")]
    [TestCase(RejectionReason.DifferentRecording, "Другая запись")]
    [TestCase(RejectionReason.NotConfirmed, "Качество не подтвердилось")]
    public void TheSheetMarksAWeakerGainAndFoldsTheRefusedOnes(RejectionReason reason, string why)
    {
        var refused = Candidate("Soulseek", "old", "mp3", 320);
        var choices = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), null, [Candidate("SoundCloud", "m", "mp3", 192), refused],
            new HashSet<string> { refused.Ref.Key }).With(new Dictionary<string, RejectionReason> { [refused.Ref.Key] = reason });
        CopyChoice? replaced = null;
        var sheet = BetterCopySheet.Create(new BetterCopyView("Song", choices, Searching: true), choice => replaced = choice, () => { }, () => { });
        var host = new SheetHost { Page = new Border() };
        var window = DesignTestApp.Show(host);
        try
        {
            host.Show(sheet);
            var rows = Visible<SettingsRow>(sheet).Select(row => AutomationProperties.GetName(row.FocusTarget)).ToList();
            var heading = ControlAutomationPeer.CreatePeerForElement(sheet.Header);
            Assert.Multiple(() =>
            {
                // The sheet focuses its header when it opens: the emulator's TalkBack stopped there on a silent title-and-line pair.
                Assert.That((heading.GetName(), heading.GetHeadingLevel(), heading.GetChildren().Count), Is.EqualTo(("Найти копию лучше, Song", 1, 0)));
                Assert.That(rows, Is.EqualTo(new[] { "SoundCloud · MP3 192, лучше, но ниже цели", "Отклонённые (1)" }));
                Assert.That(VisibleText(sheet).Select(t => t.Text), Does.Contain("Ищем ещё"));
            });

            Click((Button)Row(sheet, "Отклонённые (1)").FocusTarget);
            Assert.That(Row(sheet, "Soulseek · MP3 320").Description, Is.EqualTo(why));
            Click(ButtonNamed(sheet, "Скачать и заменить, SoundCloud · MP3 192"));
            Assert.That(replaced?.Candidate.Source, Is.EqualTo("SoundCloud"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TheSheetTellsHowLongACopyTakesAndWhatAPartLeaves()
    {
        var copy = Candidate("Soulseek", "a", "mp3", 320) with
        {
            Coverage = "19/34", IsPartial = true, SizeBytes = 160_000_000, Peer = new Core.Sources.PeerState(false, 3, 49.4),
        };
        var choices = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), null, [copy], new HashSet<string>());
        var sheet = BetterCopySheet.Create(new BetterCopyView("Album", choices), _ => { }, () => { }, () => { });
        var host = new SheetHost { Page = new Border() };
        var window = DesignTestApp.Show(host);
        try
        {
            host.Show(sheet);
            var row = Row(sheet, "Soulseek · MP3 320 · 19/34");
            Assert.That(row.Description, Does.EndWith($"{Core.Text.TextFormat.Size(160_000_000)} · очередь 3 · скорость 49 КБ/с · остальные треки не изменятся"));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void WithoutNetworkTheSheetOffersRetryAndWithoutAGainTheWishlist()
    {
        var empty = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), null, [], None);
        var retried = 0;
        var wished = 0;
        var offline = BetterCopySheet.Create(new BetterCopyView("Song", empty, Offline: true), _ => { }, () => wished++, () => retried++);
        var nothing = BetterCopySheet.Create(new BetterCopyView("Song", empty), _ => { }, () => wished++, () => retried++);
        var window = DesignTestApp.Show(new StackPanel { Children = { offline, nothing } });
        try
        {
            Assert.That(VisibleText(offline).Select(t => t.Text), Does.Contain("Нет сети. Проверьте подключение и повторите"));
            Click(ButtonNamed(offline, "Повторить"));
            Assert.That(VisibleText(nothing).Select(t => t.Text), Does.Contain("Лучшей копии не найдено"));
            Click(ButtonNamed(nothing, "В желаемое"));
            Assert.That((retried, wished), Is.EqualTo((1, 1)));
        }
        finally { window.Close(); }
    }
    [AvaloniaTest]
    public void ALateAnswerAddsItsRowAtTheEnd_AndKeepsTheRowsShown()
    {
        var current = new QualityFacts("mp3", 128);
        var first = BetterCopyChoices.Choose(current, null, [Candidate("SoundCloud", "m", "mp3", 320)], None);
        var later = BetterCopyChoices.Choose(current, null, [Candidate("SoundCloud", "m", "mp3", 320), Candidate("Soulseek", "s", "mp3", 320)], None);
        var sheet = BetterCopySheet.Create(new BetterCopyView("Song", first, Searching: true), _ => { }, () => { }, () => { });
        var body = (BetterCopyBody)sheet.Body.Content!;
        var window = DesignTestApp.Show(new StackPanel { Children = { sheet } });
        try
        {
            var shown = Row(sheet, "SoundCloud · MP3 320, качество выше: MP3 320 вместо 128");
            body.Update(new BetterCopyView("Song", later));
            var rows = Visible<SettingsRow>(sheet).Select(row => AutomationProperties.GetName(row.FocusTarget)).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(rows, Is.EqualTo(new[]
                {
                    "SoundCloud · MP3 320, качество выше: MP3 320 вместо 128", "Soulseek · MP3 320, качество выше: MP3 320 вместо 128",
                }));
                Assert.That(Row(sheet, "SoundCloud · MP3 320, качество выше: MP3 320 вместо 128"), Is.SameAs(shown), "the row and its focus stay");
                Assert.That(VisibleText(sheet).Select(t => t.Text), Does.Not.Contain("Ищем ещё"), "the sources answered");
            });
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void SourcesThatCouldNotAnswerAreNotReportedAsNoBetterCopy()
    {
        // On the emulator YouTube Music failed eight lookups and the sheet said «Лучшей копии не найдено» with «В желаемое».
        var none = BetterCopyChoices.Choose(new QualityFacts("mp3", 96), null, [], None);
        Assert.That(none.State, Is.EqualTo(BetterCopyState.NoneBetter));
        var failed = new SourceState("YouTube Music", SourceStatus.Failed, SourceFailure.NoAnswer, 0);
        var retried = 0;
        var sheet = BetterCopySheet.Create(new BetterCopyView("Нам с тобой", none) { Sources = [failed] }, _ => { }, () => { }, () => retried++);
        var window = DesignTestApp.Show(new StackPanel { Children = { sheet } });
        try
        {
            var texts = VisibleText(sheet).Select(t => t.Text).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(texts, Does.Contain("Источники не ответили").And.Contain("YouTube Music · не ответил"));
                Assert.That(texts, Does.Not.Contain("Лучшей копии не найдено").And.No.Contain("В желаемое"));
            });
            Click(ButtonNamed(sheet, "Повторить"));
            Assert.That(retried, Is.EqualTo(1), "«Повторить» searches again");

            // One source answered with nothing, another failed: no better copy among the answers, and the failed one is named.
            var answered = new SourceState("Bandcamp", SourceStatus.Done, null, 0);
            sheet.GetVisualDescendants().OfType<BetterCopyBody>().Single().Update(new BetterCopyView("Нам с тобой", none) { Sources = [answered, failed] });
            texts = VisibleText(sheet).Select(t => t.Text).ToList();
            Assert.That(texts, Does.Contain("Лучшей копии не найдено"));
            Assert.That(texts.Any(text => text?.Contains("YouTube Music · не ответил") == true), Is.True);
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void TwoCopiesOfOneSourceAndQualitySayWhichReleaseTheyComeFrom()
    {
        // On the emulator «Кукушка» showed two rows «YouTube Music · Opus 160» with the same reason and nothing else.
        var current = new QualityFacts("mp3", 128);
        var choices = BetterCopyChoices.Choose(current, null,
        [
            Candidate("YouTube Music", "a", "opus", 160) with { SourceAlbum = "Чёрный альбом" },
            Candidate("YouTube Music", "b", "opus", 160) with { SourceAlbum = "Легенда" },
        ], None);
        var sheet = BetterCopySheet.Create(new BetterCopyView("Кукушка", choices), _ => { }, () => { }, () => { });
        var window = DesignTestApp.Show(new StackPanel { Children = { sheet } });
        try
        {
            Assert.That(Visible<SettingsRow>(sheet).Select(row => AutomationProperties.GetName(row.FocusTarget)), Is.EqualTo(new[]
            {
                "YouTube Music · Opus 160, качество выше: Opus 160 вместо MP3 128 · альбом «Чёрный альбом»",
                "YouTube Music · Opus 160, качество выше: Opus 160 вместо MP3 128 · альбом «Легенда»",
            }));
        }
        finally { window.Close(); }
    }

    [AvaloniaTest]
    public void AtTwiceTheFontTheWishlistStaysInTheFixedFooterUnderALongList()
    {
        var refused = Enumerable.Range(0, 12).Select(i => Candidate("Soulseek", "s" + i, "mp3", 96)).ToList();
        var choices = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), null, refused, refused.Select(c => c.Ref.Key).ToHashSet());
        var wished = 0;
        var sheet = BetterCopySheet.Create(new BetterCopyView("Song", choices), _ => { }, () => wished++, () => { });
        var host = new SheetHost { Page = new Border() };
        var window = DesignTestApp.Show(host, font: new DesignControlTests.Font(2));
        try
        {
            host.Show(sheet);
            Click((Button)Row(sheet, "Отклонённые (12)").FocusTarget);
            window.UpdateLayout();
            var wish = ButtonNamed(sheet, "В желаемое");
            var bottom = wish.TranslatePoint(new Point(0, wish.Bounds.Height), window)!.Value.Y;
            Assert.Multiple(() =>
            {
                Assert.That(sheet.Footer!.IsVisualAncestorOf(wish), Is.True, "in the fixed footer, not in the scrolling body");
                Assert.That(sheet.Body.Extent.Height, Is.GreaterThan(sheet.Body.Viewport.Height), "the list scrolls");
                Assert.That(bottom, Is.LessThanOrEqualTo(window.Bounds.Height), "the action is on screen");
            });
            Click(wish);
            Assert.That(wished, Is.EqualTo(1));
        }
        finally { window.Close(); }
    }
}
