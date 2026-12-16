using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;

namespace PocketMusic.Tests.Health;

/// <summary>
/// «Достаточное качество»: the one target every weighing of a copy follows, and the copy that is preferred under it.
/// </summary>
public sealed class QualityGoalTests
{
    private static readonly IReadOnlySet<string> None = new HashSet<string>();

    private static QualityFacts Measured(string codec, double? kbps) => new(codec, kbps);

    private static QualityFacts Declared(string codec, double? kbps) => new(codec, kbps) { Evidence = QualityEvidence.Declared };

    private static CopyCandidate Copy(string id, string codec, double? kbps, bool partial = false) =>
        new(CandidateRef.FromSource("Soulseek", id), "Soulseek", Declared(codec, kbps)) { IsPartial = partial, Coverage = partial ? "5/12" : "12/12" };

    [TestCase("opus", 130, TargetState.Reached, TargetState.Below, TargetState.Below)]
    [TestCase("opus", 158, TargetState.Reached, TargetState.Reached, TargetState.Below)]
    [TestCase("mp3", 256, TargetState.Reached, TargetState.Below, TargetState.Below)]
    [TestCase("mp3", 320, TargetState.Reached, TargetState.Reached, TargetState.Below)]
    [TestCase("aac", 256, TargetState.Reached, TargetState.Reached, TargetState.Below)]
    [TestCase("mp3", 192, TargetState.Below, TargetState.Below, TargetState.Below)]
    [TestCase("flac", null, TargetState.Reached, TargetState.Reached, TargetState.Reached)]
    [TestCase("vorbis", 320, TargetState.NoTarget, TargetState.NoTarget, TargetState.NoTarget)]
    public void EachGoalHasItsOwnThresholds(string codec, int? kbps, TargetState standard, TargetState high, TargetState lossless)
    {
        var facts = Measured(codec, kbps);

        Assert.That((QualityTarget.Of(facts, QualityGoal.Standard), QualityTarget.Of(facts, QualityGoal.High), QualityTarget.Of(facts, QualityGoal.Lossless)),
            Is.EqualTo((standard, high, lossless)));
    }

    [Test]
    public void AnMp3V0ReachesTheLossyGoals_ADeclaredOpus160DoesNotReachMp3320()
    {
        var v0 = Measured("mp3", 240) with { V0 = true };

        Assert.Multiple(() =>
        {
            Assert.That(QualityTarget.Of(v0, QualityGoal.High), Is.EqualTo(TargetState.Reached));
            Assert.That(QualityTarget.Of(v0, QualityGoal.Lossless), Is.EqualTo(TargetState.Below));
            Assert.That(QualityTarget.Of(Declared("opus", 160), QualityGoal.Standard), Is.EqualTo(TargetState.Reached));
            Assert.That(QualityTarget.Of(Declared("opus", 160) with { Nominal = true }, QualityGoal.High), Is.EqualTo(TargetState.Below),
                "a stream of 100 to 160 kbps by the rule of its source");
            Assert.That(QualityTarget.Of(Declared("opus", 160), QualityGoal.High), Is.EqualTo(TargetState.Reached), "the bitrate a peer or a probe tells");
            Assert.That(QualityTarget.Of(Measured("opus", 160), QualityGoal.High), Is.EqualTo(TargetState.Reached));
        });
    }

    [Test]
    public void AnOpus160ItsSourceTellsOfReplacesAnOpus128_OneByTheRuleOfItsSourceDoesNot()
    {
        var current = Measured("opus", 128);

        Assert.Multiple(() =>
        {
            Assert.That(Replacement.Decide(current, Declared("opus", 160), QualityGoal.High).Outcome, Is.EqualTo(ReplacementOutcome.Gain),
                "the bitrate a peer or a probe tells of the copy");
            Assert.That(Replacement.Decide(current, Declared("opus", 160) with { Nominal = true }, QualityGoal.High).Outcome,
                Is.EqualTo(ReplacementOutcome.NoGain), "a stream of 100 to 160 kbps may be no more than the file has");
        });
    }

    [Test]
    public void AFlacIsAppliedByItselfOnlyWhenTheOwnerWantsLossless()
    {
        var standard = Replacement.Decide(Measured("mp3", 192), Declared("flac", null), QualityGoal.Standard);
        var lossless = Replacement.Decide(Measured("mp3", 320), Declared("flac", null), QualityGoal.Lossless);
        var again = Replacement.Decide(Measured("flac", null), Declared("flac", null), QualityGoal.Lossless);

        Assert.Multiple(() =>
        {
            Assert.That(standard.Outcome, Is.EqualTo(ReplacementOutcome.ManualOnly));
            Assert.That((lossless.Outcome, lossless.Automatic), Is.EqualTo((ReplacementOutcome.Gain, true)));
            Assert.That(again.Outcome, Is.EqualTo(ReplacementOutcome.NoGain), "a FLAC is never offered for a FLAC");
        });
    }

    [Test]
    public void UnderMp3320AnOpusThatReachedTheStandardIsBelow_AndAnMp3320IsAGain()
    {
        var current = Measured("opus", 140);

        Assert.Multiple(() =>
        {
            Assert.That(Replacement.Decide(current, Declared("mp3", 320), QualityGoal.Standard).Outcome, Is.EqualTo(ReplacementOutcome.ManualOnly));
            Assert.That(Replacement.Decide(current, Declared("mp3", 320), QualityGoal.High).Outcome, Is.EqualTo(ReplacementOutcome.Gain));
            Assert.That(Replacement.Decide(current, Declared("opus", 160) with { Nominal = true }, QualityGoal.High).Outcome,
                Is.EqualTo(ReplacementOutcome.NoGain), "the same stream again");
            Assert.That(Replacement.Decide(Measured("aac", 256), Declared("mp3", 320), QualityGoal.High).Outcome, Is.EqualTo(ReplacementOutcome.Tie));
        });
    }

    [Test]
    public void TheBitrateASourceTellsCounts_ItsRuleDoesNot_AndAV0ItNamesStaysV0()
    {
        var track = new TrackCopyFacts(1, "Кукушка", ["Кино"], null, null, 240_000, null, Measured("mp3", 128), 1, null, false);
        CopyCandidate Of(RawResult raw) => BetterCopySearch.Candidate(ResultNormalizer.Normalize(raw), track, raw.Source);
        var raw = new RawResult(RawKind.Track, "YouTubeMusic", "a", "Кукушка", ["Кино"], null, 240_000, 1);
        var nominal = Of(raw);
        var probed = Of(raw with { Format = new AudioFormat("opus", 160) });
        var v0 = Of(raw with { Source = "Soulseek", Id = "b", Title = "Кукушка [V0]", Format = new AudioFormat("mp3", 245) });

        Assert.Multiple(() =>
        {
            Assert.That((nominal.Quality.Nominal, QualityTarget.Of(nominal.Quality, QualityGoal.High)), Is.EqualTo((true, TargetState.Below)),
                "YouTube Music names no format");
            Assert.That((probed.Quality.Nominal, QualityTarget.Of(probed.Quality, QualityGoal.High)), Is.EqualTo((false, TargetState.Reached)));
            Assert.That((v0.Quality.V0, v0.Quality.Caption, QualityTarget.Of(v0.Quality, QualityGoal.High)), Is.EqualTo((true, "MP3 V0", TargetState.Reached)));
            var choices = BetterCopyChoices.Choose(track.Quality, null, [Copy("flac", "flac", null), probed, v0], None, QualityGoal.High, track.DurationMs);
            Assert.That(choices.Offered.Select(c => c.Candidate.Quality.Caption), Is.EqualTo(new[] { "Opus 160", "MP3 V0" }),
                "next to the lossy copies that reach the goal no FLAC is offered");
        });
    }

    [Test]
    public void TheSheetOffersAFlacOnlyWhileNoWholeLossyCopyReachesTheGoal()
    {
        var current = Measured("opus", 97);
        var choices = BetterCopyChoices.Choose(current, null, [Copy("flac", "flac", null), Copy("mp3", "mp3", 320)], None, QualityGoal.High);
        var lossless = BetterCopyChoices.Choose(current, null, [Copy("flac", "flac", null), Copy("mp3", "mp3", 320)], None, QualityGoal.Lossless);
        var partial = BetterCopyChoices.Choose(current, null, [Copy("flac", "flac", null), Copy("mp3", "mp3", 320, partial: true)], None, QualityGoal.High);

        Assert.Multiple(() =>
        {
            Assert.That(choices.Offered.Select(c => c.Candidate.Ref.Key), Is.EqualTo(new[] { "Soulseek:mp3" }));
            Assert.That(lossless.Offered.Select(c => (c.Candidate.Ref.Key, c.Decision.Outcome)), Is.EqualTo(new[]
            {
                ("Soulseek:flac", ReplacementOutcome.Gain), ("Soulseek:mp3", ReplacementOutcome.ManualOnly),
            }), "lossy copies are below «Без потерь»");
            Assert.That(partial.Offered.Select(c => c.Candidate.Ref.Key), Is.EqualTo(new[] { "Soulseek:flac", "Soulseek:mp3" }), "the FLAC has more tracks");
        });
    }

    [Test]
    public void TheCheckKeepsTheSmallestCopyThatReachesTheGoal()
    {
        var current = Measured("mp3", 128);
        Row[] copies = [new("flac", "flac", null), new("mp3", "mp3", 320), new("aac", "aac", 256), new("low", "mp3", 192)];

        Assert.Multiple(() =>
        {
            Assert.That(Best(QualityGoal.Standard), Is.EqualTo("Soulseek:aac"));
            Assert.That(Best(QualityGoal.High), Is.EqualTo("Soulseek:aac"));
            Assert.That(Best(QualityGoal.Lossless), Is.EqualTo("Soulseek:flac"));
            Assert.That(BetterCopyChoices.Choose(current, null, [Copy("low", "mp3", 192)], None).Best(null, QualityGoal.Standard)?.Candidate.Ref.Key,
                Is.EqualTo("Soulseek:low"), "below the goal, but better");
            Assert.That(BetterCopyChoices.Choose(current, null, [Copy("mp3", "mp3", 320)], None).Best(Declared("mp3", 320), QualityGoal.Standard), Is.Null,
                "the owner refused this quality");
        });

        string? Best(QualityGoal goal) => BetterCopyChoices.Choose(current, null, copies.Select(c => Copy(c.Id, c.Codec, c.Kbps)), None, goal)
            .Best(null, goal)?.Candidate.Ref.Key;
    }

    [Test]
    public void TheGoalIsSavedAndTold()
    {
        var settings = new MemorySettings();
        var quality = new QualitySettings(settings);
        var told = 0;
        quality.Changed += () => told++;

        Assert.That(quality.Goal, Is.EqualTo(QualityGoal.Standard), "until the owner chooses");
        quality.SetGoal(QualityGoal.High);
        quality.SetGoal(QualityGoal.High);

        Assert.Multiple(() =>
        {
            Assert.That((quality.Goal, told), Is.EqualTo((QualityGoal.High, 1)));
            Assert.That(QualitySettings.GoalOf(settings), Is.EqualTo(QualityGoal.High), "what the readers of the preferences see");
            Assert.That(new QualitySettings(settings).Goal, Is.EqualTo(QualityGoal.High), "after a restart");
        });
    }

    private sealed record Row(string Id, string Codec, double? Kbps);
}
