using Microsoft.ML.OnnxRuntime;
using PocketMusic.Core.Analysis.Sound;

namespace PocketMusic.Android.Analysis;

/// <summary>
/// Runs <see cref="DiscogsEffNet"/> in ONNX Runtime on the processor. The file has no Android in it: the desktop tests compile it as well and compare
/// the vectors with the reference.
/// </summary>
internal sealed class OnnxEmbeddingModel : IEmbeddingModel
{
    /// <inheritdoc />
    public SoundModelSpec Spec => DiscogsEffNet.Spec;

    /// <inheritdoc />
    public IEmbeddingSession Open(string directory)
    {
        OnnxRuntimeHost.Start();
        return new Session(directory);
    }

    private sealed class Session : IEmbeddingSession
    {
        private const int Batch = 8;
        private readonly RunOptions _run = new();
        private readonly List<InferenceSession> _open = [];
        private readonly string[] _styles = DiscogsEffNet.ReadStyles();
        private readonly InferenceSession _embeddings, _aggressive, _happy, _party, _relaxed, _sad, _danceability, _voice, _musiCnn, _arousalValence, _beats;

        internal Session(string directory)
        {
            try
            {
                _embeddings = Load(directory, DiscogsEffNet.Embeddings, 2);
                _aggressive = Load(directory, DiscogsEffNet.Aggressive, 1);
                _happy = Load(directory, DiscogsEffNet.Happy, 1);
                _party = Load(directory, DiscogsEffNet.Party, 1);
                _relaxed = Load(directory, DiscogsEffNet.Relaxed, 1);
                _sad = Load(directory, DiscogsEffNet.Sad, 1);
                _danceability = Load(directory, DiscogsEffNet.Danceability, 1);
                _voice = Load(directory, DiscogsEffNet.Voice, 1);
                _musiCnn = Load(directory, DiscogsEffNet.MusiCnn, 2);
                _arousalValence = Load(directory, DiscogsEffNet.ArousalValence, 1);
                _beats = Load(directory, DiscogsEffNet.BeatThis, 2);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private InferenceSession Load(string directory, string file, int threads)
        {
            using var options = new SessionOptions { IntraOpNumThreads = threads, InterOpNumThreads = 1 };
            // A thread that waits for work sleeps: the analysis runs beside the player and on the battery.
            options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
            var session = new InferenceSession(Path.Combine(directory, file), options);
            _open.Add(session);
            return session;
        }

        public SoundDescription? Describe(IReadOnlyList<Spectrogram> inputs, CancellationToken token)
        {
            var sound = inputs.Single(i => i.Recipe == SpectrogramRecipe.MusiCnn);
            var windows = SoundMath.Windows(sound.Frames, DiscogsEffNet.PatchFrames, DiscogsEffNet.PatchStep, DiscogsEffNet.MostPatches);
            if (windows.Length == 0) return null;

            var size = DiscogsEffNet.Spec.VectorSize;
            var vectors = new float[windows.Length * size];
            var styles = new double[_styles.Length];
            for (var first = 0; first < windows.Length; first += Batch)
            {
                token.ThrowIfCancellationRequested();
                var count = Math.Min(Batch, windows.Length - first);
                var answers = Run(_embeddings, Cut(sound, windows.AsSpan(first, count), DiscogsEffNet.PatchFrames),
                    [count, DiscogsEffNet.PatchFrames, sound.Bands], "embeddings", "activations");
                answers[0].CopyTo(vectors, first * size);
                for (var i = 0; i < answers[1].Length; i++) styles[i % styles.Length] += answers[1][i];
            }

            // Each head answers for every window; the track gets the mean.
            double Head(InferenceSession head, int output)
            {
                token.ThrowIfCancellationRequested();
                var answers = Run(head, vectors, [windows.Length, size], "activations")[0];
                return Enumerable.Range(0, windows.Length).Average(i => (double)answers[i * 2 + output]);
            }

            var (mean, spread) = SoundMath.Summarize(vectors, size);
            var (valence, arousal) = ArousalValence(sound, token);
            return new(mean, spread,
                [.. styles.Select((score, i) => new SoundStyle(_styles[i], score / windows.Length)).OrderByDescending(s => s.Score).Take(SoundTuning.Styles)],
                new(Head(_aggressive, 0), Head(_happy, 0), Head(_party, 1), Head(_relaxed, 1), Head(_sad, 1)),
                Head(_voice, 1), Head(_danceability, 0), arousal, valence, Tempo(inputs.Single(i => i.Recipe == SpectrogramRecipe.BeatThis), token));
        }

        // The window of this pair (3 s) is longer than the one of the vector (2 s), and a track that has a vector gets all its descriptions.
        private (double Valence, double Arousal) ArousalValence(Spectrogram track, CancellationToken token)
        {
            var sound = SoundMath.Fill(track, DiscogsEffNet.MoodPatchFrames);
            var windows = SoundMath.Windows(sound.Frames, DiscogsEffNet.MoodPatchFrames, DiscogsEffNet.MoodPatchStep, DiscogsEffNet.MostMoodPatches);
            token.ThrowIfCancellationRequested();
            var vectors = Run(_musiCnn, Cut(sound, windows, DiscogsEffNet.MoodPatchFrames), [windows.Length, DiscogsEffNet.MoodPatchFrames, sound.Bands], "embeddings")[0];
            var pairs = Run(_arousalValence, vectors, [windows.Length, vectors.Length / windows.Length], "model/Identity:0")[0];
            double Mean(int output) => Math.Clamp(Enumerable.Range(0, windows.Length).Average(i => (double)pairs[i * 2 + output]), 1, 9);
            return (Mean(0), Mean(1));
        }

        private double? Tempo(Spectrogram beats, CancellationToken token)
        {
            var found = new List<IReadOnlyList<int>>();
            foreach (var (start, length) in SoundMath.Middle(beats.Frames, DiscogsEffNet.TempoFrames, DiscogsEffNet.TempoWindows))
            {
                token.ThrowIfCancellationRequested();
                // The model takes one window at a time.
                found.Add(BeatTempo.Beats(Run(_beats, beats.Data.AsSpan(start * beats.Bands, length * beats.Bands).ToArray(), [1, length, beats.Bands], "beat")[0]));
            }
            return BeatTempo.Bpm(found);
        }

        private static float[] Cut(Spectrogram sound, ReadOnlySpan<int> windows, int frames)
        {
            var size = frames * sound.Bands;
            var cut = new float[windows.Length * size];
            for (var i = 0; i < windows.Length; i++) sound.Data.AsSpan(windows[i] * sound.Bands, size).CopyTo(cut.AsSpan(i * size));
            return cut;
        }

        private float[][] Run(InferenceSession session, float[] input, long[] shape, params string[] outputs)
        {
            using var value = OrtValue.CreateTensorValueFromMemory(input, shape);
            using var results = session.Run(_run, [session.InputNames[0]], [value], outputs);
            return [.. results.Select(result => result.GetTensorDataAsSpan<float>().ToArray())];
        }

        public void Dispose()
        {
            foreach (var session in _open) session.Dispose();
            _open.Clear();
            _run.Dispose();
        }
    }
}
