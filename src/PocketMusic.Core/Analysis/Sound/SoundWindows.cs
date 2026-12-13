namespace PocketMusic.Core.Analysis.Sound;

/// <summary>
/// A part of a track.
/// </summary>
/// <param name="StartMs">
/// Its beginning.
/// </param>
/// <param name="EndMs">
/// Its end, never after the end of the track.
/// </param>
public sealed record SoundInterval(long StartMs, long EndMs);

/// <summary>
/// The rows a model reads of one spectrogram of a track.
/// </summary>
/// <param name="Recipe">
/// The spectrogram.
/// </param>
/// <param name="Frames">
/// The rows the spectrogram of the whole track has.
/// </param>
/// <param name="Parts">
/// The first row and the number of rows of each window.
/// </param>
public sealed record SpectrogramParts(SpectrogramRecipe Recipe, int Frames, IReadOnlyList<(int Start, int Length)> Parts);

/// <summary>
/// The parts of a track the models hear. A pass for the models alone decodes only these.
/// </summary>
/// <param name="DurationMs">
/// The decoded length of the track.
/// </param>
/// <param name="Intervals">
/// The parts in the order of the track, apart from each other.
/// </param>
/// <param name="Inputs">
/// The rows that come out of them.
/// </param>
public sealed record SoundWindows(long DurationMs, IReadOnlyList<SoundInterval> Intervals, IReadOnlyList<SpectrogramParts> Inputs)
{
    /// <summary>
    /// An interval begins on a multiple of this. A row of both recipes and a whole number of samples at every usual rate fall on it, so the rows of an
    /// interval lie exactly where those of the whole track do.
    /// </summary>
    internal const int GridMs = 80;

    /// <summary>
    /// The sound around the rows: half a frame of the longest transform (23 ms) and the filter of the resampler (up to 3 ms), with room to spare.
    /// </summary>
    internal const int MarginMs = 40;

    /// <summary>
    /// The encoded sound a decoder gets before an interval, until it gives the same samples as in one go: the bit reservoir of MP3, the overlap of the
    /// blocks, the 80 ms Opus asks for.
    /// </summary>
    internal const int PrerollMs = 200;

    // Decoding across a gap of this length costs no more than a new start. Longer than the sound decoded around both parts, so that a stream that is
    // only read forwards never has to go back.
    private const int MergeMs = PrerollMs + 2 * GridMs;

    /// <summary>
    /// Finds the parts of a track a set of models hears.
    /// </summary>
    /// <param name="spec">
    /// The models.
    /// </param>
    /// <param name="durationMs">
    /// The decoded length of the track, as the audio analysis measured it.
    /// </param>
    /// <returns>
    /// The parts, or <see langword="null"/> when the track has to be decoded whole: the length is unknown, the models do not say what they read, or
    /// no gap is left between the parts.
    /// </returns>
    internal static SoundWindows? Plan(SoundModelSpec spec, long? durationMs)
    {
        if (spec.Rows is not { } rows || durationMs is not > 0) return null;
        var duration = durationMs.Value;
        var inputs = spec.Inputs.Select(recipe =>
        {
            var frames = Frames(recipe, duration);
            return new SpectrogramParts(recipe, frames, rows(recipe, frames));
        }).ToList();

        var intervals = new List<SoundInterval>();
        foreach (var next in inputs.SelectMany(i => i.Parts.Select(p => Around(i.Recipe, p, duration))).OrderBy(i => i.StartMs))
        {
            if (intervals.Count > 0 && next.StartMs - intervals[^1].EndMs <= MergeMs)
                intervals[^1] = intervals[^1] with { EndMs = Math.Max(intervals[^1].EndMs, next.EndMs) };
            else intervals.Add(next);
        }
        return intervals.Count == 0 || intervals[0].StartMs == 0 && intervals[0].EndMs >= duration - MergeMs ? null : new(duration, intervals, inputs);
    }

    /// <summary>
    /// The time between two rows.
    /// </summary>
    internal static int StepMs(SpectrogramRecipe recipe) => recipe == SpectrogramRecipe.MusiCnn ? 16 : 20;

    /// <summary>
    /// The rows of a whole track, as <c>native/pmaudio</c> makes them: the first one is centred on the beginning.
    /// </summary>
    internal static int Frames(SpectrogramRecipe recipe, long durationMs) =>
        (int)Math.Min(durationMs / StepMs(recipe) + 1, SoundTuning.LongestSeconds * 1000L / StepMs(recipe));

    /// <summary>
    /// Gives the spectrogram of a whole track the number of rows <see cref="Plan"/> counts with. A length in whole milliseconds may mean one row more or
    /// less than the samples give, and one row can move half of the windows by a second: the choice of the windows then has to come from the same
    /// number in both passes.
    /// </summary>
    /// <param name="sound">
    /// The spectrogram.
    /// </param>
    /// <param name="durationMs">
    /// The decoded length of the track, rounded as the audio analysis saves it.
    /// </param>
    /// <returns>
    /// The spectrogram without its last row or with a silent one more; a difference that is no rounding is left alone.
    /// </returns>
    internal static Spectrogram Align(Spectrogram sound, long durationMs)
    {
        var frames = Frames(sound.Recipe, durationMs);
        if (sound.Frames == 0 || Math.Abs(frames - sound.Frames) != 1) return sound;
        var data = sound.Data;
        Array.Resize(ref data, frames * sound.Bands);
        return sound with { Data = data };
    }

    private static SoundInterval Around(SpectrogramRecipe recipe, (int Start, int Length) part, long duration)
    {
        var step = StepMs(recipe);
        var start = Math.Max(0, (long)part.Start * step - MarginMs) / GridMs * GridMs;
        return new(start, Math.Min(duration, (long)(part.Start + part.Length - 1) * step + MarginMs));
    }
}
