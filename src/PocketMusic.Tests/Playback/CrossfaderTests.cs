using PocketMusic.Core.Playback;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// The course of a crossfade on two players and its failures.
/// </summary>
public sealed class CrossfaderTests
{
    private const long Length = 240_000;

    [Test]
    public void PreparesAheadOverlapsForTheWholeDurationAndFreesTheOldTrack()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 4_000, 1, 2));
        var started = new List<CrossfadeStart>();
        rig.Crossfader.Started += started.Add;

        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        Assert.That(rig.Deck.LeadPositionMs, Is.EqualTo(Length - 4_000 - FadeCurve.PrepareAheadMs), "the next track is prepared 6 s before the end");
        Assert.That(rig.Deck.Volumes.Count, Is.Zero, "nothing changes in the sound yet");
        rig.Deck.Incoming = IncomingState.Ready;

        rig.RunUntil(() => started.Count > 0);
        Assert.Multiple(() =>
        {
            Assert.That(started.Single(), Is.EqualTo(new CrossfadeStart(1, 2, Length - 4_000, 4_000)));
            Assert.That(rig.Deck.LeadEntryId, Is.EqualTo(2), "the new track is the lead from the start of the overlap");
            Assert.That(rig.Deck.OutgoingActive, Is.True);
            Assert.That(rig.Crossfader.IsMixing, Is.True);
            Assert.That(rig.Deck.Volumes.Last(), Is.EqualTo((0f, 1f)));
        });

        rig.Advance(2_000);
        var (lead, outgoing) = rig.Deck.Volumes.Last();
        Assert.That(lead, Is.EqualTo(outgoing).Within(1e-3), "half way both play at equal power");
        Assert.That(lead * lead + outgoing * outgoing, Is.EqualTo(1).Within(1e-4));

        var overlapStart = rig.NowMs - 2_000;
        rig.RunUntil(() => !rig.Crossfader.IsMixing);
        Assert.Multiple(() =>
        {
            Assert.That(rig.NowMs - overlapStart, Is.EqualTo(4_000).Within(FadeCurve.StepMs), "the overlap lasts the planned 4 s");
            Assert.That(rig.Deck.Volumes.Last(), Is.EqualTo((1f, 0f)));
            Assert.That(rig.Deck.Releases, Is.EqualTo(1), "the decoder of the old track is freed");
            Assert.That(rig.Deck.MaxDecoders, Is.EqualTo(2));
            Assert.That(rig.Deck.TwoDecodersMs, Is.LessThanOrEqualTo(4_000 + FadeCurve.PrepareAheadMs + FadeCurve.StepMs),
                "two decoders run at most for the overlap and the preparation");
        });
    }

    [Test]
    public void GaplessAndEndPlansNeverPrepareASecondTrack()
    {
        foreach (var plan in new TransitionPlan[] { new(TransitionStyle.Gapless, 0, 1, 2), new(TransitionStyle.End, 0, 1, null) })
        {
            var rig = new Rig(plan);
            rig.Advance((int)Length);
            Assert.That(rig.Deck.Prepares, Is.Zero, plan.Style.ToString());
        }
    }

    [Test]
    public void AnIncomingTrackThatFailsLetsTheCurrentOnePlayOut()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2));
        var started = 0;
        rig.Crossfader.Started += _ => started++;
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        rig.Deck.Incoming = IncomingState.Failed;
        rig.Advance(10);

        Assert.Multiple(() =>
        {
            Assert.That(rig.Deck.Cancels, Is.EqualTo(1), "the second player is freed");
            Assert.That(rig.Deck.Incoming, Is.EqualTo(IncomingState.None));
        });
        rig.Advance(8_000);
        Assert.That(started, Is.Zero, "the current track plays to its end without a crossfade");
        Assert.That(rig.Deck.Prepares, Is.EqualTo(1), "no second attempt for the same track");

        // The player went on to the next track by itself; the pair after it crossfades again.
        rig.Deck.NextNatively();
        rig.Crossfader.Plan = new(TransitionStyle.Crossfade, 6_000, 2, 3);
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        Assert.That(rig.Deck.Prepares, Is.EqualTo(2));
    }

    [Test]
    public void AnIncomingTrackNotReadyInTimeIsDropped()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2));
        var started = 0;
        rig.Crossfader.Started += _ => started++;
        rig.Advance((int)Length);
        Assert.That(started, Is.Zero);
        Assert.That(rig.Deck.Cancels, Is.EqualTo(1));
    }

    [Test]
    public void AFailureOfTheOldTrackLeavesTheNewOneAtFullVolume()
    {
        var rig = Mixing();
        rig.Advance(1_000);
        rig.Deck.FailOutgoing();
        rig.Advance(10);
        Assert.Multiple(() =>
        {
            Assert.That(rig.Crossfader.IsMixing, Is.False);
            Assert.That(rig.Deck.Volumes.Last(), Is.EqualTo((1f, 0f)));
            Assert.That(rig.Deck.Releases, Is.EqualTo(1));
            Assert.That(rig.Deck.LeadEntryId, Is.EqualTo(2), "the new track goes on");
        });
    }

    [Test]
    public void APauseOrACommandEndsTheOverlapAtOnce()
    {
        var paused = Mixing();
        paused.Advance(1_000);
        paused.Deck.LeadPlaying = false;
        paused.Advance(10);
        Assert.That(paused.Deck.Releases, Is.EqualTo(1), "a pause (lost focus, unplugged headphones) stops the old track too");
        Assert.That(paused.Crossfader.IsMixing, Is.False);

        var skipped = Mixing();
        skipped.Advance(500);
        skipped.Crossfader.Interrupt();
        Assert.That(skipped.Deck.Releases, Is.EqualTo(1));
        Assert.That(skipped.Deck.Volumes.Last(), Is.EqualTo((1f, 0f)));

        var armed = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2));
        armed.RunUntil(() => armed.Deck.Incoming != IncomingState.None);
        armed.Crossfader.Interrupt();
        Assert.That(armed.Deck.Cancels, Is.EqualTo(1), "a seek before the overlap drops the prepared track");
    }

    [Test]
    public void AChangedQueueDropsThePreparedTrack()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2));
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        rig.Deck.Order[1] = 9;
        rig.Crossfader.Plan = new(TransitionStyle.Crossfade, 6_000, 1, 9);
        Assert.That(rig.Deck.Cancels, Is.EqualTo(1));
        rig.Advance(10);
        Assert.That(rig.Deck.Prepares, Is.EqualTo(2), "the new next track is prepared instead");

        rig.Crossfader.Plan = new(TransitionStyle.Gapless, 0, 1, 9);
        Assert.That(rig.Deck.Cancels, Is.EqualTo(2), "the crossfade was switched off for this pair");
    }

    [Test]
    public void ANewFileOfThePreparedTrackIsPreparedInstead()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2));
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        rig.Crossfader.Plan = new(TransitionStyle.Crossfade, 6_000, 1, 2) { NextRevision = 1 };
        rig.Advance(10);

        Assert.That((rig.Deck.Cancels, rig.Deck.Prepares), Is.EqualTo((1, 2)));
    }

    [TestCase(220_000, 229_000, 6000)]
    [TestCase(232_000, 232_100, 2900)]
    public void ASeekPastTheOutroOverlapsUpToTheLastSound(long position, long start, long duration)
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6000, 1, 2)
        {
            StartMs = 215_000, AudibleEndMs = 235_000, IncomingStartMs = 2000,
        });
        var starts = new List<CrossfadeStart>();
        rig.Crossfader.Started += starts.Add;
        rig.Deck.LeadPositionMs = 214_000;
        rig.Crossfader.Step();
        rig.Crossfader.Interrupt();
        rig.Deck.LeadPositionMs = position;
        rig.Crossfader.Step();
        rig.RunUntil(() => rig.Deck.Incoming == IncomingState.Preparing);
        Assert.That(rig.Deck.PreparedPositionMs, Is.EqualTo(2000));
        rig.Advance(90);
        rig.Deck.Incoming = IncomingState.Ready;
        rig.RunUntil(() => rig.Crossfader.IsMixing);
        Assert.That(starts.Single(), Is.EqualTo(new CrossfadeStart(1, 2, start, duration)));
        rig.RunUntil(() => !rig.Crossfader.IsMixing);
        Assert.That(rig.Deck.OutgoingPositionMs, Is.EqualTo(235_000));
    }

    [Test]
    public void ASeekWithLessThanOneSecondOfSoundLeftDoesNotPrepare()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6000, 1, 2) { StartMs = 215_000, AudibleEndMs = 235_000 });
        rig.Deck.LeadPositionMs = 234_001;
        rig.Advance(1000);
        Assert.That(rig.Deck.Prepares, Is.Zero);

        rig.Crossfader.Interrupt();
        rig.Deck.LeadPositionMs = 232_000;
        rig.Crossfader.Step();
        Assert.That(rig.Deck.Prepares, Is.EqualTo(1));
    }

    [Test]
    public void ASeekIntoTheLastSecondsEndsGapless()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2));
        rig.Deck.LeadPositionMs = Length - 3_000;
        rig.Advance(3_000);
        Assert.That(rig.Deck.Prepares, Is.Zero);
    }

    [Test]
    public void ATransientLossOfFocusEndsTheOverlapWithoutAPause()
    {
        var rig = Mixing();
        rig.Advance(1_000);
        rig.Deck.LeadSuppressed = true;
        rig.Advance(10);
        Assert.Multiple(() =>
        {
            Assert.That(rig.Deck.LeadPlaying, Is.True, "the lead is still asked to play");
            Assert.That(rig.Deck.Releases, Is.EqualTo(1), "the old track does not sound on while the system holds the lead silent");
            Assert.That(rig.Crossfader.IsMixing, Is.False);
            Assert.That(rig.Deck.Volumes.Last(), Is.EqualTo((1f, 0f)));
        });
    }

    [Test]
    public void NothingIsPreparedOrStartedWhileTheLeadIsHeldSilent()
    {
        var idle = new Rig(new(TransitionStyle.Crossfade, 4_000, 1, 2));
        idle.Deck.LeadPositionMs = Length - 5_000;
        idle.Deck.LeadSuppressed = true;
        idle.Advance(3_000);
        Assert.That(idle.Deck.Prepares, Is.Zero, "a suppressed lead prepares nothing");

        var armed = new Rig(new(TransitionStyle.Crossfade, 4_000, 1, 2));
        var started = 0;
        armed.Crossfader.Started += _ => started++;
        armed.RunUntil(() => armed.Deck.Incoming != IncomingState.None);
        armed.Deck.Incoming = IncomingState.Ready;
        armed.Deck.LeadPositionMs = Length - 4_000;
        armed.Deck.LeadSuppressed = true;
        armed.Advance(3_000);
        Assert.That(started, Is.Zero, "the overlap waits for the sound");
        Assert.That(armed.Deck.Cancels, Is.Zero, "the prepared track is kept");

        armed.Deck.LeadSuppressed = false;
        armed.RunUntil(() => started > 0);
        Assert.That(armed.Crossfader.IsMixing, Is.True);
    }

    [Test]
    public void ANextTrackOfUnknownLengthPlaysGapless()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2));
        var started = 0;
        rig.Crossfader.Started += _ => started++;
        rig.Deck.IncomingLength = null;
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        rig.Deck.Incoming = IncomingState.Ready;
        rig.Advance((int)(Length - rig.Deck.LeadPositionMs));
        Assert.Multiple(() =>
        {
            Assert.That(started, Is.Zero);
            Assert.That(rig.Deck.Cancels, Is.EqualTo(1), "the second player is freed");
            Assert.That(rig.Deck.Prepares, Is.EqualTo(1), "no second attempt");
        });
    }

    [Test]
    public void AMeasuredNextTrackShorterThanTheCatalogueSaysShortensOrDropsTheOverlap()
    {
        // The catalogue promised a long track; the prepared one lasts 9 s: the overlap is a third of it.
        var shorter = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2));
        var starts = new List<CrossfadeStart>();
        shorter.Crossfader.Started += starts.Add;
        shorter.Deck.IncomingLength = 9_000;
        shorter.RunUntil(() => shorter.Deck.Incoming != IncomingState.None);
        shorter.Deck.Incoming = IncomingState.Ready;
        shorter.RunUntil(() => starts.Count > 0);
        Assert.That(starts.Single(), Is.EqualTo(new CrossfadeStart(1, 2, Length - 3_000, 3_000)));

        // 2.4 s: a third is under the shortest overlap, the pair plays gapless.
        var tooShort = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2));
        var started = 0;
        tooShort.Crossfader.Started += _ => started++;
        tooShort.Deck.IncomingLength = 2_400;
        tooShort.RunUntil(() => tooShort.Deck.Incoming != IncomingState.None);
        tooShort.Deck.Incoming = IncomingState.Ready;
        tooShort.Advance((int)(Length - tooShort.Deck.LeadPositionMs));
        Assert.That(started, Is.Zero);
        Assert.That(tooShort.Deck.Cancels, Is.EqualTo(1));

        // The track that plays turned out shorter than the catalogue said: a third of its measured length.
        var lead = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2));
        starts.Clear();
        lead.Crossfader.Started += starts.Add;
        lead.Deck.LeadDurationMs = 12_000;
        lead.Deck.LeadPositionMs = 2_000;
        lead.RunUntil(() => lead.Deck.Incoming != IncomingState.None);
        lead.Deck.Incoming = IncomingState.Ready;
        lead.RunUntil(() => starts.Count > 0);
        Assert.That(starts.Single().DurationMs, Is.EqualTo(4_000));
    }

    [Test]
    public void ADeclinedCrossfadeComesBackAfterASeekBack()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2));
        rig.Deck.LeadPositionMs = Length - 3_000;
        rig.Advance(10);
        rig.Deck.LeadPositionMs = 10_000;
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        Assert.That(rig.Deck.LeadPositionMs, Is.EqualTo(Length - 6_000 - FadeCurve.PrepareAheadMs));
    }

    [Test]
    public void ADeclinedCrossfadeComesBackForANewPair()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2));
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        rig.Deck.Incoming = IncomingState.Failed;
        rig.Advance(10);
        Assert.That(rig.Deck.Cancels, Is.EqualTo(1));

        // Another track was put next: it gets its own attempt.
        rig.Deck.Order[1] = 9;
        rig.Crossfader.Plan = new(TransitionStyle.Crossfade, 6_000, 1, 9);
        rig.Advance(10);
        Assert.That(rig.Deck.Prepares, Is.EqualTo(2));
    }

    [Test]
    public void ADeclinedCrossfadeComesBackWhenTheSettingShortensIt()
    {
        // 12 s do not fit into the 10 s left; 6 s do.
        var rig = new Rig(new(TransitionStyle.Crossfade, 12_000, 1, 2));
        rig.Deck.LeadPositionMs = Length - 10_000;
        rig.Advance(10);
        Assert.That(rig.Deck.Prepares, Is.Zero);

        rig.Crossfader.Plan = new(TransitionStyle.Crossfade, 6_000, 1, 2);
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        Assert.That(rig.Deck.Prepares, Is.EqualTo(1));
    }

    [Test]
    public void TheEndOfTheOverlapIsReported()
    {
        var rig = Mixing();
        var finished = 0;
        rig.Crossfader.Finished += () => finished++;
        rig.RunUntil(() => !rig.Crossfader.IsMixing);
        Assert.That(finished, Is.EqualTo(1));
    }

    [Test]
    public void TheNextTrackStartsAheadByTheDelayOfItsOutputAndTheOverlapLastsThePlannedTime()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2), FadeCurve.StartLatencyMs);
        rig.Deck.StartLatencyMs = 150;
        var started = new List<CrossfadeStart>();
        rig.Crossfader.Started += started.Add;
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        rig.Deck.Incoming = IncomingState.Ready;

        rig.RunUntil(() => started.Count > 0);
        Assert.That(started.Single(), Is.EqualTo(new CrossfadeStart(1, 2, Length - 6_000 - 150, 6_000)), "started 150 ms ahead");
        rig.RunUntil(() => rig.Deck.LeadPositionMs > 0);
        var heard = rig.NowMs - FadeCurve.StepMs;
        Assert.That(rig.Deck.OutgoingPositionMs - FadeCurve.StepMs, Is.EqualTo(Length - 6_000).Within(FadeCurve.StepMs),
            "the next track is heard where the planned overlap begins");
        Assert.That(rig.Deck.Volumes.SkipLast(1).Distinct().Single(), Is.EqualTo((0f, 1f)), "the old track keeps its volume until then");

        rig.Advance(3_000);
        var (lead, outgoing) = rig.Deck.Volumes.Last();
        Assert.That(lead, Is.EqualTo(outgoing).Within(0.01), "half way both play at equal power");
        rig.RunUntil(() => !rig.Crossfader.IsMixing);
        Assert.Multiple(() =>
        {
            Assert.That(rig.NowMs - heard, Is.EqualTo(6_000).Within(50), "6 000 ±50 ms of overlap");
            Assert.That(rig.Crossfader.StartLatencyMs, Is.EqualTo(150).Within(FadeCurve.StepMs));
        });
    }

    [Test]
    public void TheMeasuredDelayMovesTheNextStart()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2));
        rig.Deck.StartLatencyMs = 120;
        var started = new List<CrossfadeStart>();
        rig.Crossfader.Started += started.Add;
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        rig.Deck.Incoming = IncomingState.Ready;
        rig.RunUntil(() => started.Count > 0);
        rig.RunUntil(() => !rig.Crossfader.IsMixing);
        Assert.That(started[0].StartPositionMs, Is.EqualTo(Length - 6_000), "nothing was measured before the first crossfade");
        Assert.That(rig.Crossfader.StartLatencyMs, Is.EqualTo(120).Within(FadeCurve.StepMs), "measured from the first crossfade");

        rig.Crossfader.Plan = new(TransitionStyle.Crossfade, 6_000, 2, 3);
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        rig.Deck.Incoming = IncomingState.Ready;
        rig.RunUntil(() => started.Count > 1);
        rig.RunUntil(() => rig.Deck.LeadPositionMs > 0);
        var heardFrom = rig.Deck.OutgoingPositionMs - FadeCurve.StepMs;
        Assert.That(started[1], Is.EqualTo(new CrossfadeStart(2, 3, Length - 6_000 - rig.Crossfader.StartLatencyMs, 6_000)));
        Assert.That(heardFrom, Is.EqualTo(Length - 6_000).Within(FadeCurve.StepMs), "the second track is heard on time");
    }

    [Test]
    public void ADelayLongerThanEstimatedEndsTheFadeWithTheOldTrackAndTheNextOneStartsEarlierByIt()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2), 100);
        rig.Deck.StartLatencyMs = 400;
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        rig.Deck.Incoming = IncomingState.Ready;
        rig.RunUntil(() => rig.Crossfader.IsMixing);
        rig.RunUntil(() => rig.Deck.LeadPositionMs > 0);
        var heard = rig.NowMs - FadeCurve.StepMs;
        rig.RunUntil(() => !rig.Crossfader.IsMixing);
        Assert.Multiple(() =>
        {
            Assert.That(rig.NowMs - heard, Is.EqualTo(5_700).Within(50), "the overlap is what is left of the old track");
            Assert.That(rig.Deck.Volumes[^2].Outgoing, Is.LessThan(0.03f), "the old track has faded out, not been cut off");
            Assert.That(rig.Crossfader.StartLatencyMs, Is.EqualTo(400).Within(FadeCurve.StepMs), "a longer delay counts at once");
        });

        rig.Crossfader.Plan = new(TransitionStyle.Crossfade, 6_000, 2, 3);
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        rig.Deck.Incoming = IncomingState.Ready;
        rig.RunUntil(() => rig.Crossfader.IsMixing);
        rig.RunUntil(() => rig.Deck.LeadPositionMs > 0);
        heard = rig.NowMs - FadeCurve.StepMs;
        rig.RunUntil(() => !rig.Crossfader.IsMixing);
        Assert.That(rig.NowMs - heard, Is.EqualTo(6_000).Within(50), "the next crossfade starts early enough");
    }

    [Test]
    public void AShorterDelayLowersTheEstimateByHalves()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6_000, 1, 2), 400);
        rig.Deck.StartLatencyMs = 100;
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        rig.Deck.Incoming = IncomingState.Ready;
        rig.RunUntil(() => rig.Crossfader.IsMixing);
        rig.RunUntil(() => rig.Deck.LeadPositionMs > 0);
        var heard = rig.NowMs - FadeCurve.StepMs;
        rig.RunUntil(() => !rig.Crossfader.IsMixing);
        Assert.Multiple(() =>
        {
            Assert.That(rig.NowMs - heard, Is.EqualTo(6_000).Within(50), "a delay shorter than estimated keeps the whole overlap");
            Assert.That(rig.Crossfader.StartLatencyMs, Is.EqualTo(250).Within(FadeCurve.StepMs));
        });
    }

    [TestCase(true, 6_000)]
    [TestCase(false, 5_700)]
    public void ALateTickKeepsTheOverlapWhileTheOldTrackHasSoundAndOtherwiseEndsItWithTheTrack(bool soundLeft, long overlap)
    {
        // With sound left the planned overlap ends 3 s before the audible end; otherwise it ends with the file.
        var plan = soundLeft
            ? new TransitionPlan(TransitionStyle.Crossfade, 6_000, 1, 2) { StartMs = Length - 9_000, AudibleEndMs = Length - 1_000 }
            : new TransitionPlan(TransitionStyle.Crossfade, 6_000, 1, 2);
        var planEnd = soundLeft ? Length - 3_000 : Length;
        var rig = new Rig(plan, 150);
        rig.Deck.StartLatencyMs = 150;
        var started = new List<CrossfadeStart>();
        rig.Crossfader.Started += started.Add;
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        rig.Deck.Incoming = IncomingState.Ready;
        rig.RunUntil(() => rig.Deck.LeadPositionMs >= planEnd - 6_000 - 150 - FadeCurve.StepMs);
        Assert.That(rig.Crossfader.IsMixing, Is.False);

        // The handler runs 300 ms late, twice: at the start and while the next track is still silent.
        rig.Stall(300);
        rig.RunUntil(() => rig.Crossfader.IsMixing);
        rig.Stall(300);
        rig.RunUntil(() => rig.Deck.Volumes.Last().Lead > 0);
        var heard = planEnd - 6_000 + 300;
        rig.RunUntil(() => !rig.Crossfader.IsMixing);
        Assert.Multiple(() =>
        {
            Assert.That(started.Single().DurationMs, Is.EqualTo(overlap), "the overlap the old track has room for");
            Assert.That(rig.Deck.OutgoingPositionMs - heard, Is.EqualTo(overlap).Within(50));
            Assert.That(rig.Deck.Volumes[^2].Outgoing, Is.LessThan(0.03f), "faded out, not cut off");
            Assert.That(rig.Crossfader.StartLatencyMs, Is.EqualTo(150).Within(FadeCurve.StepMs), "a late tick does not count as delay");
        });
    }

    private static Rig Mixing()
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 4_000, 1, 2));
        rig.RunUntil(() => rig.Deck.Incoming != IncomingState.None);
        rig.Deck.Incoming = IncomingState.Ready;
        rig.RunUntil(() => rig.Crossfader.IsMixing);
        return rig;
    }

    private sealed class Rig
    {
        internal Rig(TransitionPlan plan, long startLatencyMs = 0) => Crossfader = new(Deck, startLatencyMs) { Plan = plan };

        internal FakeDeck Deck { get; } = new();
        internal Crossfader Crossfader { get; }
        internal long NowMs { get; private set; }

        internal void Advance(int milliseconds)
        {
            for (var step = 0; step < milliseconds; step += FadeCurve.StepMs)
                Tick();
        }

        // The handler of the player thread runs late: time passes without a step.
        internal void Stall(int milliseconds)
        {
            NowMs += milliseconds;
            Deck.Advance(milliseconds);
        }

        internal void RunUntil(Func<bool> condition)
        {
            for (var guard = 0; !condition(); guard++)
            {
                Assert.That(guard, Is.LessThan(100_000), "the condition was never met");
                Tick();
            }
        }

        private void Tick()
        {
            NowMs += FadeCurve.StepMs;
            Deck.Advance(FadeCurve.StepMs);
            Crossfader.Step();
        }
    }

    // The lead plays a list of entries of four minutes each; the other player holds the prepared or the outgoing track.
    private sealed class FakeDeck : ICrossfadeDeck
    {
        private int _lead;

        public List<long> Order { get; } = [1, 2, 3, 4];
        public List<(float Lead, float Outgoing)> Volumes { get; } = [];
        public int Prepares { get; private set; }
        public int Cancels { get; private set; }
        public int Releases { get; private set; }
        public int MaxDecoders { get; private set; } = 1;
        public long TwoDecodersMs { get; private set; }

        public long LeadPositionMs { get; set; }
        public long? LeadDurationMs { get; set; } = Length;
        public bool LeadPlaying { get; set; } = true;
        public bool LeadSuppressed { get; set; }
        public long? IncomingLength { get; set; } = Length;
        public long? IncomingDurationMs => Incoming == IncomingState.Ready ? IncomingLength : null;
        public long? LeadEntryId => Order[_lead];
        public long? LeadNextEntryId => _lead + 1 < Order.Count ? Order[_lead + 1] : null;
        public IncomingState Incoming { get; set; }
        public bool OutgoingActive { get; private set; }
        public long OutgoingPositionMs { get; private set; }

        public void Advance(long milliseconds)
        {
            var decoders = 1 + (Incoming != IncomingState.None || OutgoingActive ? 1 : 0);
            MaxDecoders = Math.Max(MaxDecoders, decoders);
            if (decoders == 2)
                TwoDecodersMs += milliseconds;
            if (!LeadPlaying || LeadSuppressed)
                return;
            // A started player is silent and keeps its position until its output starts.
            var silent = Math.Min(_silentMs, milliseconds);
            _silentMs -= silent;
            LeadPositionMs = Math.Min(LeadDurationMs ?? Length, LeadPositionMs + milliseconds - silent);
            if (OutgoingActive)
            {
                OutgoingPositionMs += milliseconds;
                if (OutgoingPositionMs >= Length)
                    OutgoingActive = false;
            }
        }

        public void NextNatively()
        {
            _lead++;
            LeadPositionMs = 0;
        }

        public void FailOutgoing() => OutgoingActive = false;

        public long PreparedPositionMs { get; private set; }

        public void PrepareIncoming(long positionMs = 0)
        {
            PreparedPositionMs = positionMs;
            Prepares++;
            Incoming = IncomingState.Preparing;
        }

        public void CancelIncoming()
        {
            Cancels++;
            Incoming = IncomingState.None;
        }

        public void StartIncoming()
        {
            Assert.That(Incoming, Is.EqualTo(IncomingState.Ready));
            OutgoingPositionMs = LeadPositionMs;
            OutgoingActive = true;
            Incoming = IncomingState.None;
            NextNatively();
            _silentMs = StartLatencyMs;
        }

        /// <summary>
        /// How long a started player takes to sound.
        /// </summary>
        public long StartLatencyMs { get; set; }

        private long _silentMs;

        public void SetMix(float lead, float outgoing) => Volumes.Add((lead, outgoing));

        public void ReleaseOutgoing()
        {
            Releases++;
            OutgoingActive = false;
        }
    }

    [TestCase(229000)]
    [TestCase(215000)]
    public void StartsAtThePlannedPointAndReleasesBeforeSilence(long start)
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6000, 1, 2) { StartMs = start, AudibleEndMs = 235000, IncomingStartMs = 2000 });
        rig.RunUntil(() => rig.Deck.Incoming == IncomingState.Preparing);
        Assert.That(rig.Deck.LeadPositionMs, Is.EqualTo(start - FadeCurve.PrepareAheadMs));
        Assert.That(rig.Deck.PreparedPositionMs, Is.EqualTo(2000));
        rig.Deck.Incoming = IncomingState.Ready;
        rig.RunUntil(() => rig.Crossfader.IsMixing);
        Assert.That(rig.Deck.OutgoingPositionMs, Is.EqualTo(start));
        rig.RunUntil(() => !rig.Crossfader.IsMixing);
        Assert.That(rig.NowMs, Is.EqualTo(start + 6000).Within(50));
        Assert.That(rig.Deck.Releases, Is.EqualTo(1));
    }

    [TestCase(2000)]
    [TestCase(0)]
    public void TurningOffSmoothWhileArmedDropsTheIncomingSeek(long incomingStart)
    {
        var rig = new Rig(new(TransitionStyle.Crossfade, 6000, 1, 2) { StartMs = 215000, AudibleEndMs = 235000, IncomingStartMs = incomingStart });
        rig.Deck.LeadPositionMs = 220000;
        rig.RunUntil(() => rig.Deck.Incoming == IncomingState.Preparing);
        rig.Crossfader.Plan = new(TransitionStyle.Crossfade, 6000, 1, 2);
        Assert.That(rig.Deck.Incoming, Is.EqualTo(IncomingState.None));
        rig.RunUntil(() => rig.Deck.Incoming == IncomingState.Preparing);
        Assert.That(rig.Deck.PreparedPositionMs, Is.Zero);
    }
}
