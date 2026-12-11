using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Search.Matching;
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
    public void BetterCopiesAreOfferedWithTheirReason()
    {
        var choices = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), "original",
            [Candidate("Soulseek", "a", "mp3", 320), Candidate("YouTube Music", "b", "opus", 151)], None);

        Assert.Multiple(() =>
        {
            Assert.That(choices.State, Is.EqualTo(BetterCopyState.Offered));
            Assert.That(choices.Offered.Select(c => (c.Candidate.Source, c.Decision.Outcome)), Is.EqualTo(new[]
            {
                ("Soulseek", ReplacementOutcome.Gain), ("YouTube Music", ReplacementOutcome.Gain),
            }), "in the order the sources answered");
            Assert.That(choices.Offered[0].Decision.Reason, Is.EqualTo("качество выше: MP3 320 вместо 128"));
        });
    }

    [Test]
    public void ACopyThatReachesTheTargetSoundsGoodAndKeepsTheOthersFolded()
    {
        var choices = BetterCopyChoices.Choose(new QualityFacts("opus", 132), null, [Candidate("Soulseek", "a", "mp3", 320)], None);

        Assert.Multiple(() =>
        {
            Assert.That(choices.State, Is.EqualTo(BetterCopyState.AlreadyGood));
            Assert.That(choices.Offered, Is.Empty);
            Assert.That(choices.Others.Single().Decision.Outcome, Is.EqualTo(ReplacementOutcome.Tie), "no mark «лучше»");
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
        var weak = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), null, [Candidate("Telegram", "m", "mp3", 192)], None);
        var worse = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), null, [Candidate("Telegram", "m", "mp3", 96)], None);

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
    public void TheSheetMarksAWeakerGainAndFoldsTheRefusedOnes()
    {
        var refused = Candidate("Soulseek", "old", "mp3", 320);
        var choices = BetterCopyChoices.Choose(new QualityFacts("mp3", 128), null, [Candidate("Telegram", "m", "mp3", 192), refused],
            new HashSet<string> { refused.Ref.Key });
        CopyChoice? replaced = null;
        var sheet = BetterCopySheet.Create(new BetterCopyView("Song", choices, Searching: true), choice => replaced = choice, () => { }, () => { });
        var host = new SheetHost { Page = new Border() };
        var window = DesignTestApp.Show(host);
        try
        {
            host.Show(sheet);
            var rows = Visible<SettingsRow>(sheet).Select(row => AutomationProperties.GetName(row.FocusTarget)).ToList();
            Assert.Multiple(() =>
            {
                Assert.That(rows, Is.EqualTo(new[] { "Telegram · MP3 192, лучше, но ниже цели", "Отклонённые (1)" }));
                Assert.That(VisibleText(sheet).Select(t => t.Text), Does.Contain("Ищем ещё"));
            });

            Click((Button)Row(sheet, "Отклонённые (1)").FocusTarget);
            Assert.That(Row(sheet, "Soulseek · MP3 320").Description, Is.EqualTo("Вы отклонили"));
            Click(ButtonNamed(sheet, "Скачать и заменить, Telegram · MP3 192"));
            Assert.That(replaced?.Candidate.Source, Is.EqualTo("Telegram"));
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
}
