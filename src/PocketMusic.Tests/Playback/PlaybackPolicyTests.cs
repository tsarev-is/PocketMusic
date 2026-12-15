using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Playback;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Playback;

[Category("Smoke")]
public sealed class PlaybackPolicyTests
{
    [TestCase(2, OutputKind.Speaker)]
    [TestCase(3, OutputKind.Wired)]
    [TestCase(4, OutputKind.Wired)]
    [TestCase(22, OutputKind.Wired)]
    [TestCase(8, OutputKind.Bluetooth)]
    [TestCase(23, OutputKind.Bluetooth)]
    [TestCase(26, OutputKind.Bluetooth)]
    [TestCase(27, OutputKind.Bluetooth)]
    [TestCase(30, OutputKind.Bluetooth)]
    [TestCase(9, OutputKind.Other)]
    public void AudioDeviceTypes(int platformType, OutputKind type)
        => Assert.That(AudioOutputPolicy.Classify(platformType), Is.EqualTo(type));

    private const ControllerCommands Transport = ControllerCommands.Read | ControllerCommands.Transport | ControllerCommands.ShuffleAndRepeat;
    private const ControllerCommands Car = Transport | ControllerCommands.Browse | ControllerCommands.PlayItems | ControllerCommands.Favorite;

    [TestCase(ControllerKind.Stranger, Transport)]
    [TestCase(ControllerKind.AndroidAuto, Car)]
    [TestCase(ControllerKind.System, Car)]
    [TestCase(ControllerKind.Notification, Transport | ControllerCommands.PlayItems | ControllerCommands.Favorite)]
    [TestCase(ControllerKind.OwnApp, Car | ControllerCommands.EditQueue | ControllerCommands.AppCommands)]
    public void OnlyTheOwnerEditsTheQueueAndStrangersSeeNoCollection(ControllerKind kind, ControllerCommands expected)
        => Assert.That(ControllerPolicy.For(kind), Is.EqualTo(expected));

    [TestCase(true, false, "com.pocketmusic", true, true, false, ControllerKind.OwnApp)]
    [TestCase(false, true, "com.pocketmusic", true, true, false, ControllerKind.Notification)]
    [TestCase(true, true, "com.pocketmusic", true, true, false, ControllerKind.Notification)]
    [TestCase(false, false, "com.google.android.projection.gearhead", true, false, false, ControllerKind.AndroidAuto)]
    [TestCase(false, false, "com.google.android.projection.gearhead", false, false, false, ControllerKind.Stranger)]
    [TestCase(false, false, "com.android.systemui", true, true, true, ControllerKind.System)]
    [TestCase(false, false, "com.android.systemui", false, true, true, ControllerKind.Stranger)]
    [TestCase(false, false, "com.example.notification.listener", true, true, false, ControllerKind.Stranger)]
    [TestCase(false, false, "com.example.player", true, false, false, ControllerKind.Stranger)]
    [TestCase(false, false, null, false, false, false, ControllerKind.Stranger)]
    public void ControllersAreToldApart(bool own, bool notification, string? package, bool verified, bool trusted, bool system, ControllerKind expected)
        => Assert.That(ControllerPolicy.Identify(own, notification, package, verified, trusted, system), Is.EqualTo(expected));

    [TestCase(2, true)]
    [TestCase(5, true)]
    [TestCase(7, false)]
    public void TransientLossAllowsResumeForFiveMinutes(int minutes, bool canResume)
    {
        var clock = new FakeTimeProvider();
        var focus = new FocusPolicy(clock);
        focus.Observe(true, true);
        clock.Advance(TimeSpan.FromMinutes(minutes));
        Assert.That(focus.MustPause, Is.EqualTo(!canResume));
        focus.Observe(false, false);
        Assert.That(focus.MustPause, Is.False);
    }

    [Test]
    public void OwnerPauseAndPermanentLossDisarmTransientResume()
    {
        var clock = new FakeTimeProvider();
        var focus = new FocusPolicy(clock);
        focus.Observe(false, true);
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.That(focus.MustPause, Is.False);
        focus.Observe(true, true);
        focus.Observe(false, true);
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.That(focus.MustPause, Is.False);
    }

    [TestCase(LoudnessMode.Auto, true, true, -3, -7.2, 0, LoudnessBasis.Album, -7.2)]
    [TestCase(LoudnessMode.Auto, true, false, -3, -7.2, 1, LoudnessBasis.Track, -2)]
    [TestCase(LoudnessMode.Auto, true, true, -3, null, 2, LoudnessBasis.Track, -1)]
    [TestCase(LoudnessMode.Auto, true, false, null, -7.2, 2, LoudnessBasis.Album, -5.2)]
    [TestCase(LoudnessMode.Off, true, true, -3, -7.2, 5, LoudnessBasis.Off, 0)]
    [TestCase(LoudnessMode.Auto, false, true, -3, -7.2, 5, LoudnessBasis.Unavailable, 0)]
    [TestCase(LoudnessMode.Auto, true, true, null, null, 5, LoudnessBasis.NoData, 0)]
    [TestCase(LoudnessMode.Auto, true, true, double.NaN, double.PositiveInfinity, 5, LoudnessBasis.NoData, 0)]
    public void LoudnessSelection(LoudnessMode mode, bool available, bool sameAlbum, double? track, double? album,
        double preamp, LoudnessBasis basis, double expectedDb)
    {
        var result = LoudnessPlanner.Plan(mode, available, new(track, .5, album, .9), 1, 2, sameAlbum ? 1 : 3, preamp);
        Assert.That(result.Basis, Is.EqualTo(basis));
        // The stored gains lead to -18 LUFS; the planner brings the music to -14.
        var shift = basis is LoudnessBasis.Track or LoudnessBasis.Album ? LoudnessPlanner.TargetShiftDb : 0;
        Assert.That(result.GainDb, Is.EqualTo(expectedDb + shift).Within(.00001));
    }

    [TestCase(6, .9, true)]
    [TestCase(3, .5, false)]
    [TestCase(3, null, true)]
    [TestCase(-3, .9, false)]
    public void PositiveGainUsesLimiterWhenHeadroomIsUnknownOrInsufficient(double gain, double? peak, bool limit)
    {
        var result = LoudnessPlanner.Plan(LoudnessMode.Auto, true, new(gain - LoudnessPlanner.TargetShiftDb, peak, null, null), null, null, null);
        Assert.That(result.RequiresLimiter, Is.EqualTo(limit));
    }

    [Test]
    public void LoudnessAndTimerTextsUseRussianResources()
    {
        Assert.That(PlaybackTexts.Loudness(new(LoudnessBasis.Album)), Is.EqualTo("По альбому"));
        Assert.That(PlaybackTexts.AppliedGain(new(LoudnessBasis.Album, -7.24)), Is.EqualTo("применено −7,2 дБ"));
        Assert.That(PlaybackTexts.Loudness(new(LoudnessBasis.NoData)), Is.EqualTo("Нет данных, усиление не применяется"));
        Assert.That(PlaybackTexts.Loudness(new(LoudnessBasis.Unavailable)), Is.EqualTo("Выравнивание громкости недоступно"));
        Assert.That(PlaybackTexts.Loudness(new(LoudnessBasis.Estimated, -5)), Is.EqualTo("Оценка до замера"));
        Assert.That(ShellTexts.Loudness(new(LoudnessBasis.Estimated, -5)), Is.EqualTo("Оценка до замера, применено −5,0 дБ"));
        Assert.That(PlaybackTexts.Timer(new(SleepChoice.Minutes30, TimeSpan.FromMinutes(29.5))), Is.EqualTo("30 мин"));
        Assert.That(PlaybackTexts.Timer(new(SleepChoice.EndOfTrack, null)), Is.EqualTo("Трек"));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase(" ")]
    public void DecodeFailureWithoutTitleUsesPlainMessage(string? title)
    {
        var message = new PlaybackMessage(PlaybackMessageKind.DecodeFailed, title, TrackId: 123);
        Assert.That(PlaybackTexts.Notice(message), Is.EqualTo("Не удалось воспроизвести трек"));
    }

    [TestCase(SleepChoice.Minutes15, 15)]
    [TestCase(SleepChoice.Minutes30, 30)]
    [TestCase(SleepChoice.Minutes45, 45)]
    [TestCase(SleepChoice.Minutes60, 60)]
    public void CountdownOptionsAndWallTimeFade(SleepChoice choice, int minutes)
    {
        var clock = new FakeTimeProvider();
        var timer = new SleepTimer(clock);
        timer.Set(choice);
        Assert.That(timer.Update(1, 0, 100000, true).State.Remaining, Is.EqualTo(TimeSpan.FromMinutes(minutes)));
        clock.Advance(TimeSpan.FromMinutes(minutes) - TimeSpan.FromSeconds(10));
        Assert.That(timer.Update(3, 0, 100000, true).Volume, Is.EqualTo(1));
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.That(timer.Update(3, 5000, 100000, true).Volume, Is.InRange(0.03f, 0.04f));
        clock.Advance(TimeSpan.FromSeconds(5));
        var update = timer.Update(3, 10000, 100000, true);
        Assert.That(update.Expired, Is.True);
        Assert.That(update.State, Is.EqualTo(SleepState.Off));
    }

    [Test]
    public void TimerCanBeReplacedAndDisabledAndExpiresWhileUserIsPaused()
    {
        var clock = new FakeTimeProvider();
        var timer = new SleepTimer(clock);
        timer.Set(SleepChoice.Minutes30);
        clock.Advance(TimeSpan.FromMinutes(10));
        timer.Update(1, 0, 50_000, false);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.That(timer.Update(1, 0, 50_000, true).State.Remaining, Is.EqualTo(TimeSpan.FromMinutes(15)));
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.That(timer.Update(1, 0, 50_000, false).Expired, Is.True);

        timer.Set(SleepChoice.Minutes30);
        clock.Advance(TimeSpan.FromMinutes(10));
        timer.Set(SleepChoice.Minutes15);
        Assert.That(timer.Update(1, 0, null, false).State.Remaining, Is.EqualTo(TimeSpan.FromMinutes(15)));
        timer.Set(SleepChoice.Off);
        Assert.That(timer.Update(1, 0, null, true).State, Is.EqualTo(SleepState.Off));
    }

    [Test]
    public void EndOfTrackFadeAdaptsToShortRemainderAndFollowsManualSkip()
    {
        var timer = new SleepTimer(new FakeTimeProvider());
        timer.Set(SleepChoice.EndOfTrack);
        Assert.That(timer.Update(1, 115_000, 120_000, true).Volume, Is.EqualTo(1));
        Assert.That(timer.Update(1, 117_500, 120_000, true).Volume, Is.InRange(.03f, .04f));
        Assert.That(timer.Update(2, 0, 80_000, true).Volume, Is.EqualTo(1));
        Assert.That(timer.Update(2, 75_000, 80_000, true).Volume, Is.InRange(.03f, .04f));
        Assert.That(timer.Update(2, 80_000, 80_000, false, trackEnded: true).Expired, Is.True);
    }
}
