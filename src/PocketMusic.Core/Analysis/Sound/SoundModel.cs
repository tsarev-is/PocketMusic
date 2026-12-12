using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Analysis.Sound;

/// <summary>
/// A way to turn PCM into the rows of numbers a model reads: the sample rate, the resampler, the window and the bands. The numbers are those of
/// <c>native/pmaudio</c>.
/// </summary>
public enum SpectrogramRecipe
{
    /// <summary>
    /// 16 kHz by the linear resampler, windows of 512 samples every 256, 96 bands: the input of Discogs-EffNet and MusiCNN.
    /// </summary>
    MusiCnn = 1,

    /// <summary>
    /// 22.05 kHz, windows of 1024 samples every 441 (50 a second), 128 bands: the input of Beat This!.
    /// </summary>
    BeatThis = 2,
}

/// <summary>
/// The spectrogram of one track.
/// </summary>
/// <param name="Recipe">
/// How it was made.
/// </param>
/// <param name="Bands">
/// The numbers in a row.
/// </param>
/// <param name="Data">
/// The rows one after another.
/// </param>
public sealed record Spectrogram(SpectrogramRecipe Recipe, int Bands, float[] Data)
{
    /// <summary>
    /// The rows.
    /// </summary>
    public int Frames => Data.Length / Bands;
}

/// <summary>
/// One file of a set of models: where it comes from and what it must be.
/// </summary>
/// <param name="Name">
/// The name on the phone and on the server.
/// </param>
/// <param name="Source">
/// The address.
/// </param>
/// <param name="Provider">
/// The service, for the outbound journal.
/// </param>
/// <param name="Size">
/// The size in bytes.
/// </param>
/// <param name="Sha256">
/// The expected hash, lowercase hex.
/// </param>
/// <param name="License">
/// The licence the publisher names.
/// </param>
public sealed record SoundModelFile(string Name, Uri Source, OutboundProvider Provider, long Size, string Sha256, string License);

/// <summary>
/// What the app has to know of a set of models to download it, to feed it and to keep its vectors. Another model is another value: the storage,
/// the background work and the callers read only this.
/// </summary>
/// <param name="Id">
/// The version of the set together with the version of the recipe of its input: the key of the vectors. Vectors of different keys are never compared.
/// </param>
/// <param name="Inputs">
/// The spectrograms the models read.
/// </param>
/// <param name="VectorSize">
/// The numbers in a vector.
/// </param>
/// <param name="Files">
/// The files.
/// </param>
/// <param name="Rows">
/// The first row and the number of rows of each window the models read of a spectrogram with that many rows; without it every track is decoded whole.
/// </param>
public sealed record SoundModelSpec(string Id, IReadOnlyList<SpectrogramRecipe> Inputs, int VectorSize, IReadOnlyList<SoundModelFile> Files,
    Func<SpectrogramRecipe, int, IReadOnlyList<(int Start, int Length)>>? Rows = null)
{
    /// <summary>
    /// The size of all files in bytes.
    /// </summary>
    public long Size => Files.Sum(f => f.Size);
}

/// <summary>
/// The probabilities of the five moods.
/// </summary>
/// <param name="Aggressive">
/// «Агрессивное».
/// </param>
/// <param name="Happy">
/// «Весёлое».
/// </param>
/// <param name="Party">
/// «Для вечеринки».
/// </param>
/// <param name="Relaxed">
/// «Спокойное».
/// </param>
/// <param name="Sad">
/// «Грустное».
/// </param>
public sealed record SoundMoods(double Aggressive, double Happy, double Party, double Relaxed, double Sad);

/// <summary>
/// A style and how sure the model is of it.
/// </summary>
/// <param name="Name">
/// The genre and the style as Discogs names them: <c>Electronic---Synth-pop</c>.
/// </param>
/// <param name="Score">
/// From 0 to 1.
/// </param>
public sealed record SoundStyle(string Name, double Score);

/// <summary>
/// How a track sounds.
/// </summary>
/// <param name="Vector">
/// The mean of the vectors of its windows, whole.
/// </param>
/// <param name="Spread">
/// The standard deviation of the windows around the mean.
/// </param>
/// <param name="Styles">
/// Up to five styles, the surest first.
/// </param>
/// <param name="Moods">
/// The moods.
/// </param>
/// <param name="Voice">
/// The probability of a voice.
/// </param>
/// <param name="Dance">
/// How danceable it is, from 0 to 1.
/// </param>
/// <param name="Arousal">
/// From 1 (calm) to 9 (excited); <see langword="null"/> when the track is shorter than the window of that model.
/// </param>
/// <param name="Valence">
/// From 1 (dark) to 9 (bright); <see langword="null"/> with <paramref name="Arousal"/>.
/// </param>
/// <param name="Bpm">
/// The tempo, or <see langword="null"/> when there is no steady beat.
/// </param>
public sealed record SoundDescription(float[] Vector, double Spread, IReadOnlyList<SoundStyle> Styles, SoundMoods Moods, double Voice, double Dance,
    double? Arousal, double? Valence, double? Bpm);

/// <summary>
/// The models loaded for one portion of work.
/// </summary>
public interface IEmbeddingSession : IDisposable
{
    /// <summary>
    /// Describes a track. Runs on the caller's thread and, at most, on one more.
    /// </summary>
    /// <param name="inputs">
    /// The spectrograms the model asked for.
    /// </param>
    /// <param name="token">
    /// Stops between two runs of a model.
    /// </param>
    /// <returns>
    /// The description, or <see langword="null"/> when the track is shorter than one window.
    /// </returns>
    SoundDescription? Describe(IReadOnlyList<Spectrogram> inputs, CancellationToken token);
}

/// <summary>
/// A set of models that describes how a track sounds. The host supplies the runtime; everything else sees only <see cref="Spec"/>.
/// </summary>
public interface IEmbeddingModel
{
    /// <summary>
    /// What the set is.
    /// </summary>
    SoundModelSpec Spec { get; }

    /// <summary>
    /// Loads the models.
    /// </summary>
    /// <param name="directory">
    /// The folder with the verified files.
    /// </param>
    /// <returns>
    /// The session; dispose it at the end of the portion.
    /// </returns>
    IEmbeddingSession Open(string directory);
}

/// <summary>
/// The result of one pass over a file.
/// </summary>
/// <param name="Measurements">
/// The measurements of the audio analyzer, when they were asked for.
/// </param>
/// <param name="DurationMs">
/// The decoded length.
/// </param>
/// <param name="Inputs">
/// The spectrograms, of at most <see cref="SoundTuning.LongestSeconds"/> from the start. After a pass over windows the rows outside them are empty.
/// </param>
public sealed record SoundPass(AudioMeasurements? Measurements, long DurationMs, IReadOnlyList<Spectrogram> Inputs)
{
    /// <summary>
    /// The part of the pass that made the spectrograms; the rest was the decoder.
    /// </summary>
    public TimeSpan FrontEnd { get; init; }

    /// <summary>
    /// Whether only the windows were decoded; <see langword="false"/> also when they were asked for and the file had to be read whole.
    /// </summary>
    public bool Windowed { get; init; }
}

/// <summary>
/// Which measurements to collect alongside the spectrograms.
/// </summary>
public enum SoundMeasurements
{
    /// <summary>
    /// Stop once the spectrograms are full.
    /// </summary>
    None,

    /// <summary>
    /// Measure key and timing through the end of a previously analyzed file.
    /// </summary>
    Transitions,

    /// <summary>
    /// Run the full audio analyzer for a new file.
    /// </summary>
    Full,
}

/// <summary>
/// Decodes a file once for the audio analyzer and for the models of the sound.
/// </summary>
public interface ISoundDecoder
{
    /// <summary>
    /// Reads a file.
    /// </summary>
    /// <param name="path">
    /// The file.
    /// </param>
    /// <param name="inputs">
    /// The spectrograms to make.
    /// </param>
    /// <param name="measure">
    /// The measurements to collect in this pass.
    /// </param>
    /// <param name="windows">
    /// The only parts of the track the models hear, for a pass without measurements; <see langword="null"/> to read all of it. A file that cannot be
    /// read in parts is read whole.
    /// </param>
    /// <param name="token">
    /// Stops the pass.
    /// </param>
    /// <returns>
    /// The pass.
    /// </returns>
    SoundPass Decode(string path, IReadOnlyList<SpectrogramRecipe> inputs, SoundMeasurements measure, SoundWindows? windows, CancellationToken token);
}
