using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Playback;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// The equal-power curve and «Мягкая пауза и перемотка».
/// </summary>
public sealed class FadeCurveTests
{
    [Test]
    public void TheCrossfadeKeepsEqualPower()
    {
        Assert.Multiple(() =>
        {
            Assert.That(FadeCurve.Crossfade(0, 6_000), Is.EqualTo((1f, 0f)));
            Assert.That(FadeCurve.Crossfade(6_000, 6_000).Outgoing, Is.EqualTo(0).Within(1e-6));
            Assert.That(FadeCurve.Crossfade(6_000, 6_000).Incoming, Is.EqualTo(1).Within(1e-6));
            Assert.That(FadeCurve.Crossfade(9_000, 6_000).Incoming, Is.EqualTo(1).Within(1e-6), "past the end the new track is alone");
            var previous = (Outgoing: 1f, Incoming: 0f);
            for (var ms = 0; ms <= 6_000; ms += 10)
            {
                var (outgoing, incoming) = FadeCurve.Crossfade(ms, 6_000);
                Assert.That(outgoing * outgoing + incoming * incoming, Is.EqualTo(1).Within(1e-5), $"power at {ms} ms");
                Assert.That(outgoing, Is.LessThanOrEqualTo(previous.Outgoing));
                Assert.That(incoming, Is.GreaterThanOrEqualTo(previous.Incoming));
                previous = (outgoing, incoming);
            }

            // Half way each track is 3 dB down: the sum of uncorrelated material keeps its level.
            Assert.That(20 * Math.Log10(FadeCurve.Crossfade(3_000, 6_000).Outgoing), Is.EqualTo(-3.01).Within(0.01));
        });
    }

    [Test]
    public void PauseFadesOutIn200MsAndThenPauses()
    {
        var rig = new Rig();
        rig.Fader.Run(SoftFadeKind.Pause, rig.Player.Pause);
        Assert.That(rig.Player.WantsPlayback, Is.True, "the music goes on while it fades");

        rig.Advance(100);
        Assert.That(rig.Player.Volume, Is.EqualTo(FadeCurve.FadeOut(.5)).Within(1e-4));
        Assert.That(rig.Player.WantsPlayback, Is.True);
        rig.Advance(90);
        Assert.That(rig.Player.WantsPlayback, Is.True, "190 ms: still fading");
        Assert.That(rig.Player.Volume, Is.LessThan(.1f));
        rig.Advance(10);

        Assert.Multiple(() =>
        {
            Assert.That(rig.Player.WantsPlayback, Is.False, "paused after 200 ms");
            Assert.That(rig.Player.PausedAtMs, Is.EqualTo(200));
            Assert.That(rig.Volumes.Take(rig.Volumes.Count - 1), Is.Ordered.Descending, "a smooth fade without jumps");
            Assert.That(rig.Volumes.SkipLast(1).Last(), Is.EqualTo(0), "silent when the pause comes");
            Assert.That(rig.Player.Volume, Is.EqualTo(1), "the gain is back for the next play");
            Assert.That(rig.Fader.IsActive, Is.False);
        });
    }

    [Test]
    public void ResumeStartsSilentAndFadesInOver200Ms()
    {
        var rig = new Rig(playing: false);
        rig.Fader.Run(SoftFadeKind.Resume, rig.Player.Play);
        Assert.That(rig.Player.WantsPlayback, Is.True);
        Assert.That(rig.Player.Volume, Is.EqualTo(0), "play starts silent");

        rig.Advance(100);
        Assert.That(rig.Player.Volume, Is.EqualTo(FadeCurve.FadeIn(.5)).Within(1e-4));
        rig.Advance(100);
        Assert.That(rig.Player.Volume, Is.EqualTo(1));
        Assert.That(rig.Fader.IsActive, Is.False);
    }

    [Test]
    public void ResumeWaitsForTheTrackToBuffer()
    {
        var rig = new Rig(playing: false);
        rig.Player.Buffering = true;
        rig.Fader.Run(SoftFadeKind.Resume, rig.Player.Play);
        rig.Advance(300);
        Assert.That(rig.Player.Volume, Is.EqualTo(0), "no fade-in while nothing sounds");

        rig.Player.Buffering = false;
        rig.Advance(100);
        Assert.That(rig.Player.Volume, Is.EqualTo(FadeCurve.FadeIn(.5)).Within(.05));
        rig.Advance(110);
        Assert.That(rig.Player.Volume, Is.EqualTo(1));
    }

    [Test]
    public void SkipAndSeekFadeOutActAndFadeInIn150MsEach()
    {
        var rig = new Rig();
        rig.Fader.Run(SoftFadeKind.Skip, rig.Player.Next);
        rig.Advance(140);
        Assert.That(rig.Player.Skips, Is.Zero, "the skip waits for the fade-out");
        rig.Advance(10);
        Assert.That(rig.Player.Skips, Is.EqualTo(1));
        Assert.That(rig.Player.SkippedAtMs, Is.EqualTo(150));
        Assert.That(rig.Player.Volume, Is.EqualTo(0), "the new track starts silent");
        rig.Advance(80);
        Assert.That(rig.Player.Volume, Is.EqualTo(FadeCurve.FadeIn(80 / 150.0)).Within(1e-4));
        rig.Advance(70);
        Assert.That(rig.Player.Volume, Is.EqualTo(1));
        Assert.That(rig.Fader.IsActive, Is.False);

        rig.Fader.Run(SoftFadeKind.Seek, () => rig.Player.Seek(0, 90_000));
        rig.Advance(150);
        Assert.That(rig.Player.PositionMs, Is.EqualTo(90_000));
        rig.Advance(150);
        Assert.That(rig.Player.Volume, Is.EqualTo(1));
    }

    [Test]
    public void QuickPressesShareOneFade()
    {
        var rig = new Rig();
        rig.Fader.Run(SoftFadeKind.Skip, rig.Player.Next);
        rig.Advance(50);
        rig.Fader.Run(SoftFadeKind.Skip, rig.Player.Next);
        rig.Advance(100);
        Assert.That(rig.Player.Skips, Is.EqualTo(2), "both skips run at the end of the first fade-out");

        // Play pressed while a pause still fades: the pause does not happen and the sound comes back.
        rig.Advance(200);
        rig.Fader.Run(SoftFadeKind.Pause, rig.Player.Pause);
        rig.Advance(100);
        var gain = rig.Player.Volume;
        rig.Fader.Run(SoftFadeKind.Resume, rig.Player.Play);
        rig.Advance(10);
        Assert.That(rig.Player.Volume, Is.GreaterThan(gain), "fades back in from where it was");
        rig.Advance(300);
        Assert.That(rig.Player.WantsPlayback, Is.True);
        Assert.That(rig.Player.Volume, Is.EqualTo(1));
        Assert.That(rig.Player.Pauses, Is.Zero);
    }

    [Test]
    public void SwitchedOffOrSilentCommandsRunAtOnce()
    {
        var rig = new Rig();
        rig.Fader.Enabled = false;
        rig.Fader.Run(SoftFadeKind.Pause, rig.Player.Pause);
        Assert.That(rig.Player.WantsPlayback, Is.False, "«Мягкая пауза и перемотка» off: the pause stops the sound at once");
        Assert.That(rig.Volumes, Is.Empty);

        rig.Fader.Enabled = true;
        rig.Fader.Run(SoftFadeKind.Skip, rig.Player.Next);
        Assert.That(rig.Player.Skips, Is.EqualTo(1), "nothing sounds while paused: no fade to wait for");
        rig.Fader.Run(SoftFadeKind.Resume, rig.Player.Play);
        rig.Player.Pause();
        rig.Advance(10);
        Assert.That(rig.Fader.IsActive, Is.False, "a pause from the system ends the fade-in");
        Assert.That(rig.Player.Volume, Is.EqualTo(1));
    }

    [Test]
    public void ASkipOrSeekIsDroppedWhenTheTrackChangedDuringItsFade()
    {
        var skip = new Rig();
        skip.Fader.Run(SoftFadeKind.Skip, skip.Player.Next);
        skip.Advance(50);
        // The track ended by itself (or a crossfade started) before the fade-out did.
        skip.Player.Seek(1, 0);
        skip.Advance(100);
        Assert.Multiple(() =>
        {
            Assert.That(skip.Player.Skips, Is.Zero, "the new track is not skipped too");
            Assert.That(skip.Player.CurrentIndex, Is.EqualTo(1));
        });
        skip.Advance(150);
        Assert.That(skip.Player.Volume, Is.EqualTo(1), "the sound comes back");

        var seek = new Rig();
        seek.Fader.Run(SoftFadeKind.Seek, () => seek.Player.Seek(0, 90_000));
        seek.Advance(50);
        seek.Player.Seek(1, 0);
        seek.Advance(100);
        Assert.That(seek.Player.PositionMs, Is.Zero, "the position of the old track is not applied to the new one");
        Assert.That(seek.Player.CurrentIndex, Is.EqualTo(1));
    }

    [Test]
    public void APauseStillHappensAfterAnAutomaticTransition()
    {
        var rig = new Rig();
        rig.Fader.Run(SoftFadeKind.Pause, rig.Player.Pause);
        rig.Advance(100);
        rig.Player.Seek(1, 0);
        rig.Advance(100);
        Assert.That(rig.Player.WantsPlayback, Is.False, "the listener asked for silence, whatever plays");
    }

    [Test]
    public void ANewQueueDropsTheCommandsWaitingForTheirFade()
    {
        var skip = new Rig();
        skip.Fader.Run(SoftFadeKind.Skip, skip.Player.Next);
        skip.Advance(50);
        var gain = skip.Player.Volume;
        skip.Fader.Drop();
        skip.Advance(10);
        Assert.That(skip.Player.Volume, Is.GreaterThan(gain), "the fade-out turns into a fade-in from where it was");
        skip.Advance(300);
        Assert.Multiple(() =>
        {
            Assert.That(skip.Player.Skips, Is.Zero);
            Assert.That(skip.Player.Volume, Is.EqualTo(1));
            Assert.That(skip.Fader.IsActive, Is.False);
        });

        var pause = new Rig();
        pause.Fader.Run(SoftFadeKind.Pause, pause.Player.Pause);
        pause.Advance(100);
        pause.Fader.Drop();
        pause.Advance(400);
        Assert.That(pause.Player.Pauses, Is.Zero, "the new queue plays as it was asked to");
        Assert.That(pause.Player.Volume, Is.EqualTo(1));
    }

    private sealed class Rig
    {
        internal Rig(bool playing = true)
        {
            if (playing)
                Player.Play();
            Fader = new(Clock, () => Player.IsPlaying, () => Player.WantsPlayback, gain =>
            {
                Player.SetVolume(gain);
                Volumes.Add(gain);
            }, () => 100 + Player.CurrentIndex);
        }

        internal FakeTimeProvider Clock { get; } = new();
        internal FadePlayer Player { get; } = new();
        internal SoftFader Fader { get; }
        internal List<float> Volumes { get; } = [];

        internal void Advance(int milliseconds)
        {
            for (var step = 0; step < milliseconds; step += FadeCurve.StepMs)
            {
                Clock.Advance(TimeSpan.FromMilliseconds(FadeCurve.StepMs));
                Player.NowMs += FadeCurve.StepMs;
                Fader.Step();
            }
        }
    }

    // The platform player as the coordinator drives it, with the moments the commands reached it.
    private sealed class FadePlayer : IPlaybackPlayer
    {
        public long NowMs { get; set; }
        public long? PausedAtMs { get; private set; }
        public long? SkippedAtMs { get; private set; }
        public int Skips { get; private set; }
        public int Pauses { get; private set; }
        public bool Buffering { get; set; }
        public float Volume { get; private set; } = 1;
        public int CurrentIndex { get; private set; }
        public long PositionMs { get; private set; }
        public long? DurationMs => 240_000;
        public bool IsPlaying => WantsPlayback && !Buffering;
        public bool WantsPlayback { get; private set; }
        public bool LoudnessAvailable => true;

        public void Next()
        {
            Skips++;
            SkippedAtMs = NowMs;
            Seek(CurrentIndex + 1, 0);
        }

        public void SetWindow(PlaybackWindow window, long positionMs) => Seek(window.CurrentIndex, positionMs);
        public void AddItems(int index, IReadOnlyList<WindowItem> items) { }
        public void RemoveItems(int start, int end) { }

        public void Seek(int index, long positionMs)
        {
            CurrentIndex = index;
            PositionMs = positionMs;
        }

        public void Play() => WantsPlayback = true;

        public void Pause()
        {
            Pauses++;
            PausedAtMs = NowMs;
            WantsPlayback = false;
        }

        public void SetRepeatOne(bool enabled) { }
        public void SetPauseAtEnd(bool enabled) { }
        public void SetVolume(float volume) => Volume = volume;
        public void SetGains(IReadOnlyDictionary<long, LoudnessInfo> gains) { }
    }
}
