using System.Collections.Immutable;
using System.Text.Json;

namespace PocketMusic.Core.Playback;

/// <summary>
/// The presets of the equalizer, in the order of their chips.
/// </summary>
public enum EqualizerPreset
{
    /// <summary>
    /// «Ровно»: every band at 0 dB.
    /// </summary>
    Flat,

    /// <summary>
    /// «Больше баса».
    /// </summary>
    BassBoost,

    /// <summary>
    /// «Меньше баса».
    /// </summary>
    BassCut,

    /// <summary>
    /// «Голос».
    /// </summary>
    Voice,

    /// <summary>
    /// «Больше высоких».
    /// </summary>
    TrebleBoost,

    /// <summary>
    /// «Своя»: bands edited by hand that match no other preset.
    /// </summary>
    Custom,
}

/// <summary>
/// The gains of the ten bands of the equalizer, the preset they come from and the headroom that keeps the boost from clipping.
/// </summary>
public sealed class EqualizerCurve : IEquatable<EqualizerCurve>
{
    /// <summary>
    /// The number of bands.
    /// </summary>
    public const int BandCount = 10;

    /// <summary>
    /// The step of a band, dB.
    /// </summary>
    public const decimal Step = 0.5m;

    /// <summary>
    /// The largest boost or cut of a band, dB.
    /// </summary>
    public const decimal Limit = 12m;

    /// <summary>
    /// The upper edge of the highest band, Hz.
    /// </summary>
    public const double TopFrequency = 20_000;

    private static readonly ImmutableDictionary<EqualizerPreset, ImmutableArray<decimal>> Presets =
        new Dictionary<EqualizerPreset, ImmutableArray<decimal>>
        {
            [EqualizerPreset.Flat] = [0, 0, 0, 0, 0, 0, 0, 0, 0, 0],
            [EqualizerPreset.BassBoost] = [6, 5, 4, 2, 0, 0, 0, 0, 0, 0],
            [EqualizerPreset.BassCut] = [-6, -5, -4, -2, 0, 0, 0, 0, 0, 0],
            [EqualizerPreset.Voice] = [-2, -2, -1, 0, 2, 3, 3, 2, 0, -1],
            [EqualizerPreset.TrebleBoost] = [0, 0, 0, 0, 0, 1, 2, 4, 5, 6],
        }.ToImmutableDictionary();

    private EqualizerCurve(EqualizerPreset preset, ImmutableArray<decimal> bands)
    {
        Preset = preset;
        Bands = bands;
    }

    /// <summary>
    /// The centre frequencies of the bands, Hz.
    /// </summary>
    public static ImmutableArray<int> Frequencies { get; } = [31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];

    /// <summary>
    /// The upper edge of each band, Hz: the geometric mean of its centre and the next one, <see cref="TopFrequency"/> for the last band.
    /// </summary>
    public static ImmutableArray<double> CutoffFrequencies { get; } = Enumerable.Range(0, BandCount)
        .Select(i => i + 1 < BandCount ? Math.Sqrt((double)Frequencies[i] * Frequencies[i + 1]) : TopFrequency)
        .ToImmutableArray();

    /// <summary>
    /// The named presets in the order of their chips («Своя» is not one of them).
    /// </summary>
    public static ImmutableArray<EqualizerPreset> Named { get; } =
        [EqualizerPreset.Flat, EqualizerPreset.BassBoost, EqualizerPreset.BassCut, EqualizerPreset.Voice, EqualizerPreset.TrebleBoost];

    /// <summary>
    /// «Ровно».
    /// </summary>
    public static EqualizerCurve Flat { get; } = Of(EqualizerPreset.Flat);

    /// <summary>
    /// The preset the bands come from; <see cref="EqualizerPreset.Custom"/> once they were edited and match no preset.
    /// </summary>
    public EqualizerPreset Preset { get; }

    /// <summary>
    /// The gain of each band, dB, from the lowest band up.
    /// </summary>
    public ImmutableArray<decimal> Bands { get; }

    /// <summary>
    /// The largest boost of a band, dB, or 0 when no band is raised.
    /// </summary>
    public decimal Headroom => Math.Max(0, Bands.Max());

    /// <summary>
    /// The gain before the bands, dB: lowered by the largest boost so that no band adds level above the source.
    /// </summary>
    public decimal InputGain => -Headroom;

    /// <summary>
    /// The curve of a named preset.
    /// </summary>
    /// <param name="preset">
    /// The preset; <see cref="EqualizerPreset.Custom"/> gives «Ровно».
    /// </param>
    /// <returns>
    /// The curve.
    /// </returns>
    public static EqualizerCurve Of(EqualizerPreset preset) =>
        Presets.TryGetValue(preset, out var bands) ? new(preset, bands) : Flat;

    /// <summary>
    /// A curve of the given bands, named after the preset they match.
    /// </summary>
    /// <param name="bands">
    /// Ten gains, dB; each is rounded to the step and kept within the limit.
    /// </param>
    /// <returns>
    /// The curve.
    /// </returns>
    public static EqualizerCurve FromBands(IEnumerable<decimal> bands)
    {
        var values = bands.Select(Clamp).ToImmutableArray();
        if (values.Length != BandCount)
            throw new ArgumentException("The equalizer has ten bands.", nameof(bands));
        return new(Recognize(values), values);
    }

    /// <summary>
    /// Changes one band. The curve takes the name of the preset it now matches, «Своя» when none.
    /// </summary>
    /// <param name="index">
    /// The band, from 0 for 31 Hz.
    /// </param>
    /// <param name="gain">
    /// The gain, dB; rounded to the step and kept within the limit.
    /// </param>
    /// <returns>
    /// The new curve.
    /// </returns>
    public EqualizerCurve WithBand(int index, decimal gain)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, BandCount);
        return FromBands(Bands.SetItem(index, gain));
    }

    /// <summary>
    /// Rounds a gain to the step and keeps it within the limit.
    /// </summary>
    /// <param name="gain">
    /// The gain, dB.
    /// </param>
    /// <returns>
    /// The gain the equalizer can take.
    /// </returns>
    public static decimal Clamp(decimal gain) =>
        Math.Round(Math.Clamp(gain, -Limit, Limit) / Step, MidpointRounding.AwayFromZero) * Step;

    /// <summary>
    /// Writes the curve as it is kept in the settings: <c>{"preset":"voice","bands":[...]}</c>.
    /// </summary>
    /// <returns>
    /// The JSON text.
    /// </returns>
    public string ToJson()
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("preset", PresetName(Preset));
            writer.WriteStartArray("bands");
            foreach (var band in Bands)
                writer.WriteNumberValue(band);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        return System.Text.Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// Reads a curve kept in the settings. A damaged value gives «Ровно».
    /// </summary>
    /// <param name="json">
    /// The JSON text of <see cref="ToJson"/>.
    /// </param>
    /// <returns>
    /// The curve.
    /// </returns>
    public static EqualizerCurve Parse(string json) => TryParse(json) ?? Flat;

    /// <summary>
    /// Reads a curve kept in the settings.
    /// </summary>
    /// <param name="json">
    /// The JSON text of <see cref="ToJson"/>.
    /// </param>
    /// <returns>
    /// The curve, or <see langword="null"/> when the text holds none.
    /// </returns>
    public static EqualizerCurve? TryParse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("bands", out var bands) ||
                bands.ValueKind != JsonValueKind.Array || bands.GetArrayLength() != BandCount)
                return null;
            var values = new decimal[BandCount];
            var index = 0;
            foreach (var band in bands.EnumerateArray())
            {
                if (band.ValueKind != JsonValueKind.Number || !band.TryGetDecimal(out var gain))
                    return null;
                values[index++] = gain;
            }
            return FromBands(values);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public bool Equals(EqualizerCurve? other) =>
        other is not null && Preset == other.Preset && Bands.SequenceEqual(other.Bands);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as EqualizerCurve);

    /// <inheritdoc />
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(Preset);
        foreach (var band in Bands)
            hash.Add(band);
        return hash.ToHashCode();
    }

    /// <inheritdoc />
    public override string ToString() => ToJson();

    private static EqualizerPreset Recognize(ImmutableArray<decimal> bands) =>
        Named.FirstOrDefault(preset => Presets[preset].SequenceEqual(bands), EqualizerPreset.Custom);

    private static string PresetName(EqualizerPreset preset) => preset switch
    {
        EqualizerPreset.Flat => "flat",
        EqualizerPreset.BassBoost => "bass_boost",
        EqualizerPreset.BassCut => "bass_cut",
        EqualizerPreset.Voice => "voice",
        EqualizerPreset.TrebleBoost => "treble_boost",
        _ => "custom",
    };
}

/// <summary>
/// The limiter the effect keeps on while the equalizer is on.
/// </summary>
public static class EqualizerLimiter
{
    /// <summary>
    /// The highest peak of the output, dBFS.
    /// </summary>
    public const float ThresholdDb = -1;

    /// <summary>
    /// The attack time, ms.
    /// </summary>
    public const float AttackMs = 1;

    /// <summary>
    /// The release time, ms.
    /// </summary>
    public const float ReleaseMs = 60;

    /// <summary>
    /// The compression ratio above the threshold.
    /// </summary>
    public const float Ratio = 10;

    /// <summary>
    /// The gain after the limiter, dB.
    /// </summary>
    public const float PostGainDb = 0;
}

/// <summary>
/// The tuning of the effect and of its transitions.
/// </summary>
public static class EqualizerTuning
{
    /// <summary>
    /// The frame of <c>DynamicsProcessing</c>, ms: 40 ms gives an FFT of 2048 points at 44.1 and 48 kHz, so that every band,
    /// 31 Hz too, holds bins of its own (the default 10 ms leaves the band of 62 Hz empty at 44.1 kHz).
    /// </summary>
    public const float FrameDurationMs = 40;

    /// <summary>
    /// The highest sample peak of the source while the equalizer is on, dBFS. The bands never add level after the headroom,
    /// so the equalized signal stays near this ceiling; the margin to <see cref="EqualizerLimiter.ThresholdDb"/> takes the small
    /// overshoot that filtering can give, and the limiter of the effect stays on behind it.
    /// </summary>
    public const float SourceCeilingDb = -1.5f;

    /// <summary>
    /// How long the output fades out before the effect is enabled or released, ms.
    /// </summary>
    public const int FadeOutMs = 30;

    /// <summary>
    /// How long the output stays silent after the switch, ms: the effect fills its frame with silence first.
    /// </summary>
    public const int SettleMs = 60;

    /// <summary>
    /// How long the system takes to ramp the volume of the player back, ms.
    /// </summary>
    public const int FadeInMs = 20;

    /// <summary>
    /// The wait after the first notice of a new output before the route is read, ms.
    /// </summary>
    public const int RouteDelayMs = 150;

    /// <summary>
    /// The shortest interval between two saved positions of a slider that is being dragged, ms.
    /// </summary>
    public const int DragSaveIntervalMs = 50;

    /// <summary>
    /// The number of FFT bins each band holds in <c>DynamicsProcessing</c>: its FFT has the next power of two of the frame,
    /// a band stops at the bin nearest to its upper edge and starts after the previous band.
    /// </summary>
    /// <param name="sampleRate">
    /// The sample rate, Hz.
    /// </param>
    /// <param name="frameDurationMs">
    /// The frame, ms.
    /// </param>
    /// <returns>
    /// The bins of each band, from 31 Hz up.
    /// </returns>
    public static int[] BandBins(int sampleRate, float frameDurationMs)
    {
        var block = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(8, (int)(frameDurationMs * sampleRate / 1000)));
        var bins = new int[EqualizerCurve.BandCount];
        var start = 0;
        for (var i = 0; i < bins.Length; i++)
        {
            var stop = (int)(0.5 + EqualizerCurve.CutoffFrequencies[i] * block / sampleRate);
            bins[i] = Math.Max(0, stop - start + 1);
            start = Math.Max(start, stop + 1);
        }
        return bins;
    }
}
