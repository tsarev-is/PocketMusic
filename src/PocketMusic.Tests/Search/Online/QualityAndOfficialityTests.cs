using PocketMusic.Core.Search.Matching;
using PocketMusic.Core.Sources;

namespace PocketMusic.Tests.Search.Online;

/// <summary>
/// The officiality of copies of every source, the availability of Soulseek peers, the target of quality and the decision about a replacement.
/// </summary>
public sealed class QualityAndOfficialityTests
{
    private static RawResult Copy(string source, double officiality, AudioFormat? format, PeerState? peer = null) =>
        new(RawKind.Track, source, source + ":" + format?.Codec + format?.BitrateKbps + peer?.QueueLength, "Reckoner", ["Radiohead"], "In Rainbows", 290_000,
            officiality) { Format = format, Peer = peer };

    private static RawResult Best(params RawResult[] copies) => copies.OrderBy(CopyRanking.Of, CopyRanking.Instance).First();

    [Test]
    public void ArtTrackOfYouTubeMusicBeatsAnMp3320FromSoulseek()
    {
        var art = Copy("YouTubeMusic", Officiality.Release, new AudioFormat("opus", 160));
        var file = Copy("Soulseek", Officiality.OfFile(fullTags: true), new AudioFormat("mp3", 320), new PeerState(true, 0, 500));

        Assert.That(Best(file, art), Is.SameAs(art));
    }

    [Test]
    public void BandcampOfTheArtistBeatsAReuploadOnSoundCloud()
    {
        var bandcamp = Copy("Bandcamp", Officiality.Release, new AudioFormat("mp3", 128));
        var reupload = Copy("SoundCloud", Officiality.Reupload, new AudioFormat("mp3", 320));

        Assert.That(Best(reupload, bandcamp), Is.SameAs(bandcamp));
    }

    [Test]
    public void SoundCloudAccountOfTheArtistIsBetweenAnOfficialChannelAndATaggedFile()
    {
        Assert.That(new[] { Officiality.Release, Officiality.OfficialChannel, Officiality.ArtistAccount, Officiality.TaggedFile, Officiality.Reupload },
            Is.Ordered.Descending);
        Assert.That(Officiality.OfFile(false), Is.EqualTo(Officiality.Reupload), "a file without full tags counts as a reupload");
    }

    [Test]
    public void Mp3320BeatsFlacOfTheSameOfficiality()
    {
        var mp3 = Copy("Soulseek", Officiality.TaggedFile, new AudioFormat("mp3", 320));
        var flac = Copy("Soulseek", Officiality.TaggedFile, new AudioFormat("flac", null));

        Assert.That(Best(flac, mp3), Is.SameAs(mp3));
    }

    [Test]
    public void Opus128BeatsFlacOfTheSameOfficiality()
    {
        var opus = Copy("Soulseek", Officiality.TaggedFile, new AudioFormat("opus", 128));
        var flac = Copy("Soulseek", Officiality.TaggedFile, new AudioFormat("flac", null));

        Assert.That(Best(flac, opus), Is.SameAs(opus));
    }

    [Test]
    public void FlacBeatsOtherLossy()
    {
        var flac = Copy("Soulseek", Officiality.TaggedFile, new AudioFormat("flac", null));
        var low = Copy("Soulseek", Officiality.TaggedFile, new AudioFormat("mp3", 192));

        Assert.That(Best(low, flac), Is.SameAs(flac));
    }

    [Test]
    public void PeerWithAFreeSlotBeatsAQueueOfForty()
    {
        var free = Copy("Soulseek", Officiality.TaggedFile, new AudioFormat("mp3", 320), new PeerState(true, 0, 100));
        var queued = Copy("Soulseek", Officiality.TaggedFile, new AudioFormat("mp3", 320), new PeerState(false, 40, 100));

        Assert.That(Best(queued, free), Is.SameAs(free));
        Assert.That(CopyAvailability.Of(free.Peer!), Is.EqualTo(0.1).Within(1e-9));
        Assert.That(CopyAvailability.Of(queued.Peer!), Is.EqualTo(-0.05 * Math.Log(41)).Within(1e-9));
    }

    [Test]
    public void FasterPeerIsMoreAvailableAndNeutralSpeedAddsNothing()
    {
        Assert.That(CopyAvailability.Of(new PeerState(false, 0, 1000)), Is.GreaterThan(CopyAvailability.Of(new PeerState(false, 0, 100))));
        Assert.That(CopyAvailability.Of(new PeerState(false, 0, CopyAvailability.NeutralSpeedKBps)), Is.EqualTo(0).Within(1e-9));
    }

    [Test]
    public void SourcesWithoutPeersAreAvailableUnlessRestricted()
    {
        Assert.That(CopyAvailability.Of(Copy("YouTubeMusic", 1, null)), Is.EqualTo(1));
        Assert.That(CopyAvailability.Of(Copy("YouTubeMusic", 1, null) with { Restriction = SourceRestriction.SubscriptionOnly }), Is.EqualTo(0));
    }

    [Test]
    public void ReasonOfABetterCopyIsOfficialityFirst()
    {
        var soulseek = new CopyRank(Officiality.TaggedFile, new AudioFormat("mp3", 320));
        var art = new CopyRank(Officiality.Release, new AudioFormat("opus", 160));

        Assert.That(CopyRanking.ReasonOf(art, soulseek), Is.EqualTo(BetterCopyReason.Officiality));
    }

    [Test]
    public void ReasonOfABetterCopyOfTheSameOfficialityIsQuality()
    {
        var low = new CopyRank(Officiality.TaggedFile, new AudioFormat("mp3", 128));
        var high = new CopyRank(Officiality.TaggedFile, new AudioFormat("mp3", 320));

        Assert.That(CopyRanking.ReasonOf(high, low), Is.EqualTo(BetterCopyReason.Quality));
    }

    [Test]
    public void OnlyMoreAvailableOrPopularGivesNoReason()
    {
        var shown = new CopyRank(Officiality.TaggedFile, new AudioFormat("mp3", 320), Availability: -0.1);
        var later = new CopyRank(Officiality.TaggedFile, new AudioFormat("mp3", 320), Availability: 0.1, Popularity: 1000);

        Assert.That(CopyRanking.ReasonOf(later, shown), Is.EqualTo(BetterCopyReason.None));
        Assert.That(CopyRanking.ReasonOf(new CopyRank(Officiality.Release), new CopyRank(Officiality.Release)), Is.EqualTo(BetterCopyReason.None),
            "without formats there is no quality to compare");
    }

    // ---------- The target of quality ----------

    private static QualityFacts Q(string codec, double? kbps) => new(codec, kbps);

    [TestCase("opus", 127.6, TargetState.Reached)]
    [TestCase("opus", 125.5, TargetState.Reached)]
    [TestCase("opus", 125.0, TargetState.Below)]
    [TestCase("opus", 132.0, TargetState.Reached)]
    [TestCase("mp3", 250.9, TargetState.Reached)]
    [TestCase("mp3", 250.0, TargetState.Below)]
    [TestCase("aac", 256.0, TargetState.Reached)]
    [TestCase("m4a", 128.0, TargetState.Below)]
    [TestCase("mp3", 128.0, TargetState.Below)]
    [TestCase("vorbis", 320.0, TargetState.NoTarget)]
    public void TargetFollowsTheTable(string codec, double kbps, TargetState expected)
    {
        Assert.That(QualityTarget.Of(Q(codec, kbps)), Is.EqualTo(expected));
    }

    [Test]
    public void Mp3V0ReachesTheTargetAt230()
    {
        Assert.That(QualityTarget.Of(Q("mp3", 230) with { V0 = true }), Is.EqualTo(TargetState.Reached));
        Assert.That(QualityTarget.Of(Q("mp3", 230)), Is.EqualTo(TargetState.Below), "without the encoder header 230 is below 256");
    }

    [Test]
    public void FlacReachesTheTargetUnlessATranscodeIsConfirmed()
    {
        Assert.That(QualityTarget.Of(Q("flac", null)), Is.EqualTo(TargetState.Reached));
        Assert.That(QualityTarget.Of(Q("flac", null) with { TranscodeConfirmed = true }), Is.EqualTo(TargetState.Below));
    }

    [Test]
    public void BitrateNotMeasuredIsUndeterminedAndGivesNoGain()
    {
        var current = Q("mp3", null);

        Assert.That(QualityTarget.Of(current), Is.EqualTo(TargetState.Undetermined));
        var decision = Replacement.Decide(current, Q("mp3", 320));
        Assert.That(decision.Outcome, Is.EqualTo(ReplacementOutcome.NoGain));
        Assert.That(decision.Target, Is.EqualTo(TargetState.Undetermined));
        Assert.That(decision.Automatic, Is.False);
    }

    // ---------- The decision about a replacement ----------

    [Test]
    public void OfficialBandcampMp3128DoesNotReplaceOpus132()
    {
        var decision = Replacement.Decide(Q("opus", 132) with { Officiality = Officiality.Release },
            Q("mp3", 128) with { Officiality = Officiality.Release });

        Assert.That(decision.Outcome, Is.EqualTo(ReplacementOutcome.NoGain));
    }

    [Test]
    public void Mp3320ReplacesMp3128WithAReason()
    {
        var decision = Replacement.Decide(Q("mp3", 128), Q("mp3", 320));

        Assert.That(decision.Outcome, Is.EqualTo(ReplacementOutcome.Gain));
        Assert.That(decision.Reason, Is.EqualTo("качество выше: MP3 320 вместо 128"));
        Assert.That(decision.Automatic, Is.True);
    }

    [Test]
    public void AnotherCodecNamesTheCurrentOneInTheReason()
    {
        // On the emulator «Кукушка» (MP3 128) read «качество выше: Opus 160 вместо 128».
        var decision = Replacement.Decide(Q("mp3", 128), Q("opus", 160));

        Assert.That(decision.Outcome, Is.EqualTo(ReplacementOutcome.Gain));
        Assert.That(decision.Reason, Is.EqualTo("качество выше: Opus 160 вместо MP3 128"));
    }

    [Test]
    public void Opus132AgainstMp3320IsOfferedByHand()
    {
        var decision = Replacement.Decide(Q("opus", 132), Q("mp3", 320));
        Assert.Multiple(() =>
        {
            Assert.That(decision.Outcome, Is.EqualTo(ReplacementOutcome.ManualOnly));
            Assert.That(decision.Automatic, Is.False, "a file that sounds well is not replaced by itself");
            Assert.That(decision.Reason, Is.EqualTo("качество выше: MP3 320 вместо Opus 132"));
        });
    }

    [TestCase("opus", 138, "aac", 256, ReplacementOutcome.ManualOnly)]
    [TestCase("mp3", 256, "mp3", 320, ReplacementOutcome.ManualOnly)]
    [TestCase("opus", 138, "mp3", 256, ReplacementOutcome.Tie)]
    [TestCase("mp3", 320, "aac", 256, ReplacementOutcome.Tie)]
    [TestCase("aac", 256, "mp3", 320, ReplacementOutcome.Tie)]
    [TestCase("opus", 126, "opus", 160, ReplacementOutcome.Tie)]
    public void OfTwoGoodCopiesOnlyAClearlyBetterOneIsOffered(string codec, double kbps, string other, double otherKbps, ReplacementOutcome outcome) =>
        Assert.That(Replacement.Decide(Q(codec, kbps), Q(other, otherKbps)).Outcome, Is.EqualTo(outcome));

    [Test]
    public void TheNominalBitrateOfOpusPromisesNothing()
    {
        var nominal = Q("opus", 160) with { Evidence = QualityEvidence.Declared, Nominal = true };
        Assert.Multiple(() =>
        {
            Assert.That(Replacement.Decide(Q("opus", 123), nominal).Outcome, Is.EqualTo(ReplacementOutcome.NoGain), "the same stream again");
            Assert.That(Replacement.Decide(Q("opus", 70), nominal).Outcome, Is.EqualTo(ReplacementOutcome.Gain));
            Assert.That(Replacement.Decide(Q("opus", 70), nominal with { Nominal = false }).Outcome, Is.EqualTo(ReplacementOutcome.Gain),
                "a bitrate the source tells of the copy");
        });
    }

    [Test]
    public void LossyNeverReplacesFlac()
    {
        Assert.That(Replacement.Decide(Q("flac", null), Q("mp3", 320)).Outcome, Is.EqualTo(ReplacementOutcome.NoGain));
    }

    [Test]
    public void OnlyFlacForAac128IsManualOnlyWithMoreSpace()
    {
        var decision = Replacement.Decide(Q("aac", 128), Q("flac", null) with { SizeBytes = 34_000_000 });

        Assert.That(decision.Outcome, Is.EqualTo(ReplacementOutcome.ManualOnly));
        Assert.That(decision.Reason, Is.EqualTo("качество выше: FLAC вместо AAC 128, больше места"));
        Assert.That(Replacement.Decide(Q("mp3", 320), Q("flac", null)).Reason, Is.EqualTo("больше места"));
        Assert.That(decision.Automatic, Is.False);
    }

    [Test]
    public void Mp3320AndFlacForAac128RankTheMp3First()
    {
        var mp3 = Q("mp3", 320);
        var flac = Q("flac", null);

        var ranked = Replacement.Rank(Q("aac", 128), [flac, mp3]);

        Assert.That(ranked[0].Candidate, Is.SameAs(mp3));
        Assert.That(ranked[0].Decision.Outcome, Is.EqualTo(ReplacementOutcome.Gain));
        Assert.That(ranked[1].Decision.Outcome, Is.EqualTo(ReplacementOutcome.ManualOnly));
        Assert.That(ranked[1].Decision.Reason, Does.EndWith("больше места"));
    }

    [Test]
    public void AlbumTrackReplacesTheSoundOfAClipAtAGoodBitrate()
    {
        var decision = Replacement.Decide(Q("opus", 160) with { FromClip = true }, Q("opus", 160) with { LinkedAlbumTrack = true });

        Assert.That(decision.Outcome, Is.EqualTo(ReplacementOutcome.SourceFix));
        Assert.That(decision.Reason, Is.EqualTo("альбомная версия вместо звука из клипа"));
        Assert.That(decision.Automatic, Is.True);
    }

    [Test]
    public void Mp3192ForMp3128IsManualOnlyBelowTheTarget()
    {
        var decision = Replacement.Decide(Q("mp3", 128), Q("mp3", 192));

        Assert.That(decision.Outcome, Is.EqualTo(ReplacementOutcome.ManualOnly));
        Assert.That(decision.Reason, Is.EqualTo("лучше, но ниже цели"));
    }

    [Test]
    public void LowerCandidateBelowTheTargetGivesNoGain()
    {
        Assert.That(Replacement.Decide(Q("mp3", 192), Q("mp3", 128)).Outcome, Is.EqualTo(ReplacementOutcome.NoGain));
    }

    [Test]
    public void VorbisGetsACandidateThatReachesTheTargetOnlyByHand()
    {
        Assert.That(Replacement.Decide(Q("vorbis", 160), Q("mp3", 320)).Outcome, Is.EqualTo(ReplacementOutcome.ManualOnly));
    }

    [Test]
    public void OfficialitySettlesOnlyTies()
    {
        var official = Q("opus", 160) with { Officiality = Officiality.Release };
        var better = Q("mp3", 320) with { Officiality = Officiality.TaggedFile };
        var ranked = Replacement.Rank(Q("mp3", 128), [official, better, Q("mp3", 192) with { Officiality = Officiality.Release }]);

        Assert.That(ranked[0].Candidate, Is.SameAs(official), "both gains: the more official one first");
        Assert.That(ranked[1].Candidate, Is.SameAs(better));
        Assert.That(ranked[2].Decision.Outcome, Is.EqualTo(ReplacementOutcome.ManualOnly));
    }

    [Test]
    public void FlacIsOfferedByHandEvenWhenTheCurrentFileReachesTheTarget()
    {
        var decision = Replacement.Decide(Q("opus", 132), Q("flac", null) with { Evidence = QualityEvidence.Declared });

        Assert.That(decision.Outcome, Is.EqualTo(ReplacementOutcome.ManualOnly));
        Assert.That(decision.Reason, Does.EndWith(Replacement.MoreSpace));
        Assert.That(decision.Automatic, Is.False);
    }

    [Test]
    public void FlacAlbumTrackOfAClipIsStillOnlyByHand()
    {
        var decision = Replacement.Decide(Q("opus", 160) with { FromClip = true }, Q("flac", null) with { LinkedAlbumTrack = true });

        Assert.That(decision.Outcome, Is.EqualTo(ReplacementOutcome.ManualOnly));
        Assert.That(decision.Automatic, Is.False);
    }

    [Test]
    public void GenuineFlacForAConfirmedTranscodeIsOfferedByHand()
    {
        Assert.That(Replacement.Decide(Q("flac", null) with { TranscodeConfirmed = true }, Q("flac", null)).Outcome, Is.EqualTo(ReplacementOutcome.ManualOnly));
        Assert.That(Replacement.Decide(Q("flac", null), Q("flac", null)).Outcome, Is.EqualTo(ReplacementOutcome.NoGain));
    }

    [Test]
    public void FileThatWasNotAnalysedIsUndeterminedWhateverItsCodec()
    {
        Assert.That(QualityTarget.Of(Q("flac", null) with { Evidence = QualityEvidence.NotAnalyzed }), Is.EqualTo(TargetState.Undetermined));
        Assert.That(QualityTarget.Of(Q("mp3", 230) with { V0 = true, Evidence = QualityEvidence.NotAnalyzed }), Is.EqualTo(TargetState.Undetermined));
        Assert.That(QualityTarget.Of(Q("flac", null) with { Evidence = QualityEvidence.Declared }), Is.EqualTo(TargetState.Reached));
    }

    [Test]
    public void NoReplacementIsAskedBeforeTheAnalysisEvenForTheAlbumTrackOfAClip()
    {
        var current = Q("opus", 160) with { FromClip = true, Evidence = QualityEvidence.NotAnalyzed };

        Assert.That(Replacement.Decide(current, Q("opus", 160) with { LinkedAlbumTrack = true }).Outcome, Is.EqualTo(ReplacementOutcome.NoGain));
        Assert.That(Replacement.Decide(current, Q("flac", null)).Outcome, Is.EqualTo(ReplacementOutcome.NoGain));
        Assert.That(Replacement.Decide(current, Q("mp3", 320)).Automatic, Is.False);
    }

    [Test]
    public void Declared320MeasuredAt128IsRefused()
    {
        var check = Replacement.Confirm(Q("mp3", 128), Q("mp3", 320), Q("mp3", 128));

        Assert.That(check.Rejected, Is.True);
        Assert.That(check.Reason, Is.EqualTo("Качество не подтвердилось"));
        Assert.That(check.Decision.Outcome, Is.EqualTo(ReplacementOutcome.NoGain));
    }

    [Test]
    public void MeasuredAsDeclaredIsConfirmed()
    {
        var check = Replacement.Confirm(Q("mp3", 128), Q("mp3", 320), Q("mp3", 318));

        Assert.That(check.Rejected, Is.False);
        Assert.That(check.Decision.Outcome, Is.EqualTo(ReplacementOutcome.Gain));
    }

    [Test]
    public void ClipFixSurvivesTheMeasurement()
    {
        var check = Replacement.Confirm(Q("opus", 160) with { FromClip = true }, Q("opus", 160) with { LinkedAlbumTrack = true }, Q("opus", 150));

        Assert.That(check.Rejected, Is.False);
        Assert.That(check.Decision.Outcome, Is.EqualTo(ReplacementOutcome.SourceFix));
    }
}
