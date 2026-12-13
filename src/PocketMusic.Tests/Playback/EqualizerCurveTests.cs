using Microsoft.Extensions.Logging.Abstractions;
using PocketMusic.Core.Diagnostics;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Playback;
using PocketMusic.Core.Settings;
using PocketMusic.Tests.Library;

namespace PocketMusic.Tests.Playback;

/// <summary>
/// The curve of the equalizer: presets, steps, headroom against clipping and the settings <c>playback.eq.*</c>.
/// </summary>
public sealed class EqualizerCurveTests
{
    private static readonly decimal[] BassBoost = [6, 5, 4, 2, 0, 0, 0, 0, 0, 0];

    [Test]
    public void PresetsHaveTheBandsOfTheDesign()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EqualizerCurve.Frequencies, Is.EqualTo(new[] { 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 }));
            Assert.That(EqualizerCurve.Of(EqualizerPreset.Flat).Bands, Is.All.EqualTo(0m));
            Assert.That(EqualizerCurve.Of(EqualizerPreset.BassBoost).Bands, Is.EqualTo(BassBoost));
            Assert.That(EqualizerCurve.Of(EqualizerPreset.BassCut).Bands, Is.EqualTo(new decimal[] { -6, -5, -4, -2, 0, 0, 0, 0, 0, 0 }));
            Assert.That(EqualizerCurve.Of(EqualizerPreset.Voice).Bands, Is.EqualTo(new decimal[] { -2, -2, -1, 0, 2, 3, 3, 2, 0, -1 }));
            Assert.That(EqualizerCurve.Of(EqualizerPreset.TrebleBoost).Bands, Is.EqualTo(new decimal[] { 0, 0, 0, 0, 0, 1, 2, 4, 5, 6 }));
            Assert.That(EqualizerCurve.Named, Is.EqualTo(new[] { EqualizerPreset.Flat, EqualizerPreset.BassBoost, EqualizerPreset.BassCut,
                EqualizerPreset.Voice, EqualizerPreset.TrebleBoost }));
            foreach (var preset in EqualizerCurve.Named)
                Assert.That(EqualizerCurve.Of(preset).Preset, Is.EqualTo(preset));
        });
    }

    [Test]
    public void BassBoostLowersTheLevelBySixDecibels()
    {
        var curve = EqualizerCurve.Of(EqualizerPreset.BassBoost);
        Assert.Multiple(() =>
        {
            Assert.That(curve.Headroom, Is.EqualTo(6m));
            Assert.That(curve.InputGain, Is.EqualTo(-6m));
            Assert.That(EqualizerCurve.Of(EqualizerPreset.TrebleBoost).InputGain, Is.EqualTo(-6m));
            Assert.That(EqualizerCurve.Of(EqualizerPreset.Voice).InputGain, Is.EqualTo(-3m));
            Assert.That(EqualizerCurve.Flat.InputGain, Is.Zero);
            Assert.That(EqualizerCurve.Of(EqualizerPreset.BassCut).Headroom, Is.Zero, "a cut never raises the level");
        });
    }

    [Test]
    public void NoBandAddsLevelAboveTheSource()
    {
        // A 0 dBFS peak in any band leaves the equalizer at or below 0 dBFS before the limiter (-1 dBFS) takes the rest.
        var random = new Random(76);
        var curves = EqualizerCurve.Named.Select(EqualizerCurve.Of).ToList();
        for (var i = 0; i < 500; i++)
            curves.Add(EqualizerCurve.FromBands(Enumerable.Range(0, EqualizerCurve.BandCount).Select(_ => (decimal)(random.Next(-24, 25) * 0.5))));
        curves.Add(EqualizerCurve.FromBands(Enumerable.Repeat(EqualizerCurve.Limit, EqualizerCurve.BandCount)));
        foreach (var curve in curves)
        {
            Assert.That(curve.Bands.Max() + curve.InputGain, Is.LessThanOrEqualTo(0m), curve.ToJson());
            Assert.That(curve.Bands.Max() + curve.InputGain, Is.EqualTo(Math.Min(0, curve.Bands.Max())), "the level is lowered no more than needed");
        }
        Assert.Multiple(() =>
        {
            Assert.That(EqualizerLimiter.ThresholdDb, Is.EqualTo(-1f));
            Assert.That(EqualizerLimiter.AttackMs, Is.EqualTo(1f));
            Assert.That(EqualizerLimiter.ReleaseMs, Is.EqualTo(60f));
            Assert.That(EqualizerLimiter.Ratio, Is.EqualTo(10f));
            Assert.That(EqualizerLimiter.PostGainDb, Is.Zero);
        });
    }

    [Test]
    public void TheSourceCeilingKeepsTheEqualizedPeakBelowTheLimiter()
    {
        // The bands never add level after the headroom, so a source held at its ceiling stays below -1 dBFS after the bands too.
        Assert.That(EqualizerTuning.SourceCeilingDb, Is.LessThan(EqualizerLimiter.ThresholdDb));
        foreach (var curve in EqualizerCurve.Named.Select(EqualizerCurve.Of)
            .Append(EqualizerCurve.FromBands(Enumerable.Repeat(EqualizerCurve.Limit, EqualizerCurve.BandCount)))
            .Append(EqualizerCurve.FromBands([12, -12, 12, -12, 12, -12, 12, -12, 12, -12])))
        {
            var loudestBand = (float)(curve.Bands.Max() + curve.InputGain);
            Assert.That(EqualizerTuning.SourceCeilingDb + loudestBand, Is.LessThanOrEqualTo(EqualizerLimiter.ThresholdDb), curve.ToJson());
        }
    }

    [TestCase(44_100)]
    [TestCase(48_000)]
    public void EveryBandHoldsBinsOfItsOwnAtTheChosenFrame(int sampleRate)
    {
        var bins = EqualizerTuning.BandBins(sampleRate, EqualizerTuning.FrameDurationMs);
        Assert.That(bins, Is.All.GreaterThanOrEqualTo(2), string.Join(",", bins));
    }

    [Test]
    public void TheDefaultFrameLeavesTheLowBandsWithoutBins()
    {
        // The model agrees with DynamicsProcessing: at 10 ms the band of 62 Hz is empty at 44.1 kHz and 31 Hz holds only DC at 48 kHz.
        Assert.Multiple(() =>
        {
            Assert.That(EqualizerTuning.BandBins(44_100, 10)[1], Is.Zero);
            Assert.That(EqualizerTuning.BandBins(48_000, 10)[0], Is.EqualTo(1));
            Assert.That(EqualizerTuning.BandBins(44_100, EqualizerTuning.FrameDurationMs).Sum(), Is.EqualTo(
                (int)(0.5 + EqualizerCurve.TopFrequency * 2048 / 44_100) + 1), "40 ms gives an FFT of 2048 points");
        });
    }

    [Test]
    public void ASwitchOfTheEffectAndANewOutputAreHeardWithin200Milliseconds()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EqualizerTuning.FadeOutMs + EqualizerTuning.SettleMs + EqualizerTuning.FadeInMs, Is.LessThanOrEqualTo(200));
            Assert.That(EqualizerTuning.SettleMs, Is.GreaterThanOrEqualTo(EqualizerTuning.FrameDurationMs), "the effect has filled its frame");
            Assert.That(EqualizerTuning.RouteDelayMs, Is.LessThan(200));
            Assert.That(EqualizerTuning.DragSaveIntervalMs, Is.LessThan(200));
        });
    }

    [Test]
    public void BandsMoveInHalfDecibelStepsWithinTwelveDecibels()
    {
        var curve = EqualizerCurve.Flat;
        Assert.Multiple(() =>
        {
            Assert.That(curve.WithBand(0, 0.3m).Bands[0], Is.EqualTo(0.5m));
            Assert.That(curve.WithBand(0, 0.2m).Bands[0], Is.Zero);
            Assert.That(curve.WithBand(9, 15).Bands[9], Is.EqualTo(12m));
            Assert.That(curve.WithBand(9, -40).Bands[9], Is.EqualTo(-12m));
            Assert.That(() => curve.WithBand(10, 1), Throws.InstanceOf<ArgumentOutOfRangeException>());
            Assert.That(() => EqualizerCurve.FromBands([1, 2]), Throws.ArgumentException);
        });
    }

    [Test]
    public void EditingABandOfVoiceMakesTheCurveCustom()
    {
        var voice = EqualizerCurve.Of(EqualizerPreset.Voice);
        var edited = voice.WithBand(7, voice.Bands[7] + 2);
        Assert.Multiple(() =>
        {
            Assert.That(EqualizerCurve.Frequencies[7], Is.EqualTo(4000));
            Assert.That(edited.Preset, Is.EqualTo(EqualizerPreset.Custom));
            Assert.That(edited.Bands[7], Is.EqualTo(4m));
            Assert.That(edited.Bands.RemoveAt(7), Is.EqualTo(voice.Bands.RemoveAt(7)));
            Assert.That(edited.WithBand(7, 2).Preset, Is.EqualTo(EqualizerPreset.Voice), "back to the bands of a preset, back to its name");
            Assert.That(EqualizerCurve.Flat.WithBand(0, 6).WithBand(1, 5).WithBand(2, 4).WithBand(3, 2).Preset, Is.EqualTo(EqualizerPreset.BassBoost));
        });
    }

    [Test]
    public void BandEdgesLieBetweenTheCentres()
    {
        var edges = EqualizerCurve.CutoffFrequencies;
        Assert.Multiple(() =>
        {
            Assert.That(edges, Has.Length.EqualTo(EqualizerCurve.BandCount));
            Assert.That(edges[0], Is.EqualTo(Math.Sqrt(31 * 62)).Within(1e-9));
            Assert.That(edges[2], Is.EqualTo(Math.Sqrt(125 * 250)).Within(1e-9));
            Assert.That(edges[^1], Is.EqualTo(EqualizerCurve.TopFrequency));
            for (var i = 0; i < EqualizerCurve.BandCount; i++)
                Assert.That(edges[i], Is.GreaterThan(EqualizerCurve.Frequencies[i]));
            for (var i = 0; i + 1 < EqualizerCurve.BandCount; i++)
                Assert.That(edges[i], Is.LessThan(EqualizerCurve.Frequencies[i + 1]));
        });
    }

    [Test]
    public void CurvesSurviveTheirTextAndDamageGivesFlat()
    {
        var custom = EqualizerCurve.Of(EqualizerPreset.Voice).WithBand(7, 4);
        Assert.Multiple(() =>
        {
            Assert.That(EqualizerCurve.Parse(custom.ToJson()), Is.EqualTo(custom));
            Assert.That(EqualizerCurve.Of(EqualizerPreset.BassBoost).ToJson(), Is.EqualTo("""{"preset":"bass_boost","bands":[6,5,4,2,0,0,0,0,0,0]}"""));
            Assert.That(custom.ToJson(), Does.StartWith("""{"preset":"custom","""));
            Assert.That(EqualizerCurve.Parse("""{"preset":"voice","bands":[6,5,4,2,0,0,0,0,0,0]}""").Preset, Is.EqualTo(EqualizerPreset.BassBoost),
                "the bands decide the name");
            Assert.That(EqualizerCurve.Parse("""{"bands":[30,0,0,0,0,0,0,0,0,0.3]}""").Bands, Is.EqualTo(new[] { 12m, 0, 0, 0, 0, 0, 0, 0, 0, 0.5m }));
            Assert.That(EqualizerCurve.Parse("not json"), Is.EqualTo(EqualizerCurve.Flat));
            Assert.That(EqualizerCurve.Parse("""{"bands":[1,2,3]}"""), Is.EqualTo(EqualizerCurve.Flat));
            Assert.That(EqualizerCurve.Parse("""{"bands":["a",0,0,0,0,0,0,0,0,0]}"""), Is.EqualTo(EqualizerCurve.Flat));
            Assert.That(EqualizerCurve.Parse("[]"), Is.EqualTo(EqualizerCurve.Flat));
        });
    }

    [Test]
    public async Task AnOldDatabaseWithoutTheKeysGivesAnEqualizerThatIsOff()
    {
        await using var library = await TempLibrary.CreateAsync();
        await library.Writer.ExecuteAsync(db => db.Execute(
            "INSERT INTO app_setting(key, value, updated_at) VALUES('playback.preamp_db', '2', 0)"));
        var store = new SettingsStore(library.Writer, library.Time, NullLogger<SettingsStore>.Instance);
        store.Reload();
        Assert.Multiple(() =>
        {
            Assert.That(store.Get(EqualizerSettings.Enabled), Is.False);
            Assert.That(store.Get(EqualizerSettings.Shared), Is.Null);
            Assert.That(store.Get(EqualizerSettings.Speaker), Is.EqualTo(EqualizerCurve.Flat));
            Assert.That(EqualizerSettings.Effective(store, OutputKind.Wired), Is.Null);
        });

        await store.SetAsync(EqualizerSettings.Enabled, true);
        await store.SetAsync(EqualizerSettings.Wired, EqualizerCurve.Of(EqualizerPreset.BassBoost));
        await store.SetAsync(EqualizerSettings.Speaker, EqualizerCurve.Flat);
        await library.Writer.ExecuteAsync(db => db.Execute(
            "INSERT INTO app_setting(key, value, updated_at) VALUES('playback.eq.bluetooth', 'broken', 0)"));
        var restarted = new SettingsStore(library.Writer, library.Time, NullLogger<SettingsStore>.Instance);
        restarted.Reload();
        Assert.Multiple(() =>
        {
            Assert.That(EqualizerSettings.Effective(restarted, OutputKind.Wired), Is.EqualTo(EqualizerCurve.Of(EqualizerPreset.BassBoost)));
            Assert.That(EqualizerSettings.Effective(restarted, OutputKind.Bluetooth), Is.EqualTo(EqualizerCurve.Flat));
            Assert.That(library.Count("SELECT count(*) FROM app_setting WHERE key = 'playback.eq.speaker'"), Is.Zero, "«Ровно» is the default and is not stored");
        });
    }

    [Test]
    public void KeysArePublicSettingsOfTheOpenBackup()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EqualizerSettings.Names, Is.EquivalentTo(new[] { "playback.eq.enabled", "playback.eq.shared", "playback.eq.speaker",
                "playback.eq.wired", "playback.eq.bluetooth", "playback.eq.car" }));
            foreach (var name in EqualizerSettings.Names)
                Assert.That(LogRedactor.IsSecret(name), Is.False, name);
        });
    }

    [Test]
    public void OutputsMapToTheirProfiles()
    {
        Assert.Multiple(() =>
        {
            Assert.That(EqualizerSettings.ProfileOf(OutputKind.Speaker), Is.EqualTo(EqualizerProfile.Speaker));
            Assert.That(EqualizerSettings.ProfileOf(OutputKind.Wired), Is.EqualTo(EqualizerProfile.Wired));
            Assert.That(EqualizerSettings.ProfileOf(OutputKind.Bluetooth), Is.EqualTo(EqualizerProfile.Bluetooth));
            Assert.That(EqualizerSettings.ProfileOf(OutputKind.Car), Is.EqualTo(EqualizerProfile.Car));
            Assert.That(EqualizerSettings.ProfileOf(OutputKind.Other), Is.EqualTo(EqualizerProfile.Wired));
        });
    }
}
